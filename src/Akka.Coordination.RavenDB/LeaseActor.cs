using Akka.Actor;
using Akka.Coordination.RavenDb.Api;
using Akka.Event;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Runs the RavenDB calls of a <see cref="RavenDbLease"/>. ReceiveAsync handles one message at a time, also across
    /// awaits, so Acquire, Release and the heartbeat never run at the same time: a Release waits for the acquire or the
    /// heartbeat in progress.
    /// </summary>
    // The handlers must not use ConfigureAwait(false): they continue on the actor's context
#pragma warning disable RDB0002
    internal sealed class LeaseActor : ReceiveActor, IWithTimers
    {
        private const string HeartbeatKey = "heartbeat";

        private readonly RavenDbLease _lease;
        private readonly IRavenDbLeaseApi _api;
        private readonly ILoggingAdapter _log = Context.GetLogger();

        // Each write sets the value's @expires to the write time + heartbeat-timeout
        private readonly TimeSpan _ttl;

        // How often the owner refreshes the value
        private readonly TimeSpan _interval;


        // The longest wait for a RavenDB call (both writes of WriteOursAsync together)
        private readonly TimeSpan _operationTimeout;

        // The index of our value; 0 when not held
        private long _index;

        // The @expires (UTC) of our last successful write: the lease is ours until then
        private DateTime _validUntil;

        private Action<Exception>? _onLost;

        public ITimerScheduler Timers { get; set; } = null!;

        public LeaseActor(RavenDbLease lease, IRavenDbLeaseApi api)
        {
            _lease = lease;
            _api = api;

            var timeouts = lease.Settings.TimeoutSettings;
            _ttl = timeouts.HeartbeatTimeout;
            _interval = timeouts.HeartbeatInterval;
            _operationTimeout = timeouts.OperationTimeout;

            ReceiveAsync<LeaseMessages.Acquire>(OnAcquireAsync);
            ReceiveAsync<LeaseMessages.Heartbeat>(_ => OnHeartbeatAsync());
            ReceiveAsync<LeaseMessages.Release>(_ => OnReleaseAsync());
        }

        private string LeaseName => _lease.Settings.LeaseName;

        private string OwnerName => _lease.Settings.OwnerName;

        private async Task OnAcquireAsync(LeaseMessages.Acquire message)
        {
            var sender = Sender;
            try
            {
                // Not held: index 0, RavenDB accepts the write only when the lease doesn't exist.
                // Held: our index, so RavenDB also confirms that no other owner took the lease meanwhile
                var expires = DateTime.UtcNow + _ttl;
                var result = await WriteOursAsync(expires, _operationTimeout);
                if (!result.Successful)
                {
                    // Held until now: the lease is lost, reported like the heartbeat does
                    if (_index != 0)
                        Lose(result.Current is null ? new LeaseException($"Lease [{LeaseName}] for [{OwnerName}] no longer exists") : null);

                    sender.Tell(false);
                    return;
                }

                Hold(result.Current!.Index, expires);
                Timers.StartPeriodicTimer(HeartbeatKey, LeaseMessages.Heartbeat.Instance, _interval);

                // Set after the answer is decided: the heartbeat that may call it runs only after this message
                _onLost = message.OnLost;
                sender.Tell(true);
            }
            catch (Exception e)
            {
                sender.Tell(new Status.Failure(ToLeaseException(e, "acquire")));
            }
        }

        private async Task OnHeartbeatAsync()
        {
            // Released meanwhile
            if (_index == 0)
                return;

            // RavenDB may be unreachable, so it can't tell us that the value expired: the deadline is checked here, and
            // the write never waits past it
            var now = DateTime.UtcNow;
            var timeLeft = _validUntil - now;
            if (timeLeft > TimeSpan.Zero)
            {
                try
                {
                    var expires = now + _ttl;
                    var result = await WriteOursAsync(expires, timeLeft < _operationTimeout ? timeLeft : _operationTimeout);
                    if (result.Successful)
                        Hold(result.Current!.Index, expires);
                    else // Akka expects null when another owner has the lease, and the cause otherwise
                        Lose(result.Current is null ? new LeaseException($"Lease [{LeaseName}] for [{OwnerName}] no longer exists") : null);

                    return;
                }
                catch (Exception e)
                {
                    _log.Warning(e, "Failed to refresh lease [{0}] for [{1}]", LeaseName, OwnerName);
                }
            }

            // The next tick comes at most one interval from now: when that is past the deadline, the lease ends now,
            // a little early rather than after another owner may have taken it. The clock is read again: the failed write
            // may have taken up to timeLeft
            if (_validUntil - DateTime.UtcNow < _interval)
                Lose(new LeaseTimeoutException($"Lease [{LeaseName}] for [{OwnerName}] was not refreshed in time"));
        }

        private async Task OnReleaseAsync()
        {
            var sender = Sender;
            try
            {
                try
                {
                    // Deletes only our value: when it is gone or has another owner, it is left alone
                    if (_index != 0)
                    {
                        using var cts = new CancellationTokenSource(_operationTimeout);
                        var result = await _api.DeleteAsync(LeaseName, _index, cts.Token);

                        // No Heartbeat message runs here (the mailbox waits for this handler), but the index may still
                        // have moved: an earlier heartbeat write that timed out may have been applied by RavenDB.
                        // Repeated while the value is ours with another index, like WriteOursAsync
                        while (!result.Successful && result.Current is { } current && current.Owner == OwnerName)
                            result = await _api.DeleteAsync(LeaseName, current.Index, cts.Token);

                        if (!result.Successful)
                            _log.Info("Lease [{0}] for [{1}] was no longer ours when released", LeaseName, OwnerName);
                    }
                }
                finally
                {
                    // Whatever the delete did, we no longer claim the lease; done before the answer, so CheckLease is
                    // false once Release returns
                    Clear();
                }

                sender.Tell(true);
            }
            catch (Exception e)
            {
                sender.Tell(new Status.Failure(ToLeaseException(e, "release")));
            }
        }

        // Writes our lease with the expected index. When it is rejected because the value is ours with another index,
        // writes again with that index: an earlier write may have timed out here and still been applied, or this node
        // restarted before its old value expired
        private async Task<LeaseWriteResult> WriteOursAsync(DateTime expires, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);

            var result = await _api.WriteAsync(LeaseName, OwnerName, _index, expires, cts.Token)
                .ConfigureAwait(false);

            // Repeated while the value is ours with another index: another of our timed-out writes may be applied
            // in between. It stops once the value is gone or has another owner: the refusal goes back to the caller,
            // which loses the lease. All the writes share one timeout and one expiration
            while (!result.Successful && result.Current is { } current && current.Owner == OwnerName)
                result = await _api.WriteAsync(LeaseName, OwnerName, current.Index, expires, cts.Token)
                    .ConfigureAwait(false);

            return result;
        }

        // The deadline is the @expires RavenDB stored with the write
        private void Hold(long index, DateTime expires)
        {
            _index = index;
            _validUntil = expires;
            _lease.SetValidUntil(_validUntil);
        }

        private void Clear()
        {
            _index = 0;
            _lease.SetValidUntil(DateTime.MinValue);
            Timers.CancelAll();
        }

        private void Lose(Exception? cause)
        {
            Clear();
            _log.Warning("Lease [{0}] for [{1}] was lost: {2}", LeaseName, OwnerName, cause?.Message ?? "another owner has it");

            try
            {
                _onLost?.Invoke(cause!);
            }
            catch (Exception e)
            {
                _log.Error(e, "Lease lost callback of [{0}] for [{1}] failed", LeaseName, OwnerName);
            }
        }

        private LeaseException ToLeaseException(Exception e, string operation)
            => e as LeaseException ?? new LeaseException($"Failed to {operation} lease [{LeaseName}] for [{OwnerName}]: {e.Message}", e);
    }
#pragma warning restore RDB0002
}

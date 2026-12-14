using Akka.Actor;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.Event;
using Akka.RavenDb.Common;
using System.Diagnostics;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// A lease stored in RavenDB as a compare-exchange value. Configured in the <c>akka.coordination.lease.ravendb</c>
    /// section (see <see cref="DefaultConfiguration"/>) and created by Akka's <see cref="LeaseProvider"/>.
    /// </summary>
    public sealed class RavenDbLease : Lease
    {
        // The whole state while the lease is held. It is replaced as a whole, never changed in place,
        // so a reader always sees an index and a deadline that belong together
        private sealed class Held
        {
            public Held(long index, TimeSpan validUntil, CancellationTokenSource heartbeat)
            {
                Index = index;
                ValidUntil = validUntil;
                Heartbeat = heartbeat;
            }

            // The compare-exchange index of our last successful write
            public long Index { get; }

            // Last successful write + heartbeat-timeout - margin, on the monotonic clock (Clock), so a
            // change of the system clock can't move it
            public TimeSpan ValidUntil { get; }

            // Stops the heartbeat of this holding
            public CancellationTokenSource Heartbeat { get; }
        }

        private readonly IRavenDbLeaseApi _api;
        private readonly ILoggingAdapter _log;

        // Each write sets the value's @expires to the write time + heartbeat-timeout
        private readonly TimeSpan _ttl;

        // How often the owner refreshes the value
        private readonly TimeSpan _interval;

        // The longest wait for a single RavenDB call
        private readonly TimeSpan _operationTimeout;

        // The owner stops claiming the lease this long before its value can expire, which covers a clock difference
        // between the owner and the RavenDB server
        private readonly TimeSpan _margin;

        // null when the lease is not held
        private Held? _held;

        // The acquire attempt in progress, shared by concurrent callers
        private Task<bool>? _acquiring;

        // The release in progress. An acquire waits for it: the release may still delete our value, and with it
        // the lease the acquire would take
        private Task? _releasing;

        // Called when the lease is lost after it was acquired
        private Action<Exception>? _onLost;

        // Canceled when the actor system terminates: stops the heartbeat
        private readonly CancellationTokenSource _stopped = new();

        // The monotonic clock for local deadlines: unlike DateTime.UtcNow, a change of the system clock doesn't move it.
        // Only read after it starts, which is safe from any thread
        private static readonly Stopwatch Clock = Stopwatch.StartNew();

        /// <summary>
        /// The default lease configuration (the <c>akka.coordination.lease.ravendb</c> section). Add it as a fallback
        /// to the actor system configuration, so the lease section has its <c>lease-class</c> and defaults.
        /// </summary>
        public static Config DefaultConfiguration
            => ConfigurationFactory.FromResource<RavenDbLease>("Akka.Coordination.RavenDb.reference.conf");

        /// <summary>
        /// Called by <see cref="LeaseProvider"/>.
        /// </summary>
        public RavenDbLease(LeaseSettings settings, ExtendedActorSystem system) : this(settings, system, api: null)
        {
        }

        // The api is given by tests; otherwise it is created on the lease's store
        internal RavenDbLease(LeaseSettings settings, ExtendedActorSystem system, IRavenDbLeaseApi? api) : base(settings)
        {
            var timeoutSettings = settings.TimeoutSettings;

            // The owner gives up 2 x heartbeat-interval before the value expires, so it needs a few refreshes before that
            if (timeoutSettings.HeartbeatInterval.Ticks * 3 >= timeoutSettings.HeartbeatTimeout.Ticks)
                throw new ConfigurationException(
                    $"RavenDB lease setting 'heartbeat-interval' ({timeoutSettings.HeartbeatInterval}) must be less than a third of " +
                    $"'heartbeat-timeout' ({timeoutSettings.HeartbeatTimeout})");

            _ttl = timeoutSettings.HeartbeatTimeout;
            _interval = timeoutSettings.HeartbeatInterval;
            _operationTimeout = timeoutSettings.OperationTimeout;
            _margin = _interval + _interval;
            _log = Logging.GetLogger(system, GetType());

            _api = api ?? new RavenDbLeaseApi(GetStore(RavenDbLeaseSettings.Create(settings.LeaseConfig), RavenDbStores.Get(system)));

            system.WhenTerminated.ContinueWith(_ => _stopped.Cancel(), TaskContinuationOptions.ExecuteSynchronously);
        }

        // The stores are shared, so all the leases of one connection (Sharding makes one per shard) use one store
        private static IDocumentStore GetStore(RavenDbLeaseSettings settings, RavenDbStores stores)
        {
            if (settings.StoreName is not null)
                return stores.GetStore(settings.StoreName);

            if (settings.Name is not null)
                return stores.GetStore(new RavenDbStoreSettings(settings.Urls, settings.Name, settings.CertificatePath));

            return stores.FindStore(RavenDbStoreSettings.DefaultStoreName)
                   ?? throw new ConfigurationException(
                       "RavenDB lease has no connection: set 'store-name', or 'urls' and 'name', or configure the default store " +
                       $"'{RavenDbStoreSettings.ConfigPath}.{RavenDbStoreSettings.DefaultStoreName}'");
        }

        public override Task<bool> Acquire() => Acquire(null);

        /// <summary>
        /// Tries to acquire the lease. <paramref name="leaseLostCallback"/> is called when the lease is lost after it was
        /// acquired, with the cause, or <c>null</c> when another owner took it.
        /// A call made while another acquire is in progress shares that acquire's result, and its own callback is not used.
        /// Calling <see cref="Acquire(Action{Exception})"/> again after the lease is acquired replaces the callback.
        /// </summary>
        public override Task<bool> Acquire(Action<Exception>? leaseLostCallback)
        {
            if (IsValid(Volatile.Read(ref _held)))
            {
                // Already ours: only the callback changes
                Volatile.Write(ref _onLost, leaseLostCallback);
                return Task.FromResult(true);
            }

            // Two parallel attempts would fight over the index: the second one would rewrite the value the first one
            // just wrote, and the first one's next refresh would fail. So concurrent callers share one attempt
            var attempt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var running = Interlocked.CompareExchange(ref _acquiring, attempt.Task, null);
            if (running != null)
                return running;

            Volatile.Write(ref _onLost, leaseLostCallback);
            _ = AcquireOnceAsync(attempt);
            return attempt.Task;
        }

        private async Task AcquireOnceAsync(TaskCompletionSource<bool> attempt)
        {
            Held? taken = null;
            try
            {
                // A release in progress may still delete our value: wait for it, so it can't delete what this attempt takes
                if (Volatile.Read(ref _releasing) is { } releasing)
                    await releasing.ConfigureAwait(false);

                // An attempt that finished just before this one started may already hold the lease
                var acquired = IsValid(Volatile.Read(ref _held));
                if (!acquired)
                {
                    taken = await TakeAsync().ConfigureAwait(false);
                    acquired = taken != null;
                }

                Volatile.Write(ref _acquiring, null);
                attempt.SetResult(acquired);
            }
            catch (Exception e)
            {
                Volatile.Write(ref _acquiring, null);
                attempt.SetException(e as LeaseException
                                     ?? new LeaseException($"Failed to acquire lease [{Settings.LeaseName}] for [{Settings.OwnerName}]: {e.Message}", e));
            }

            // Akka's contract: the lost callback must not run before the acquire's task completes,
            // so the heartbeat (which may call it) starts only now
            if (taken != null)
                _ = HeartbeatAsync(taken);
        }

        // Writes the lease for this owner. Returns the new state, or null when another owner holds the lease
        private async Task<Held?> TakeAsync()
        {
            // Index 0: RavenDB accepts the write only when the lease doesn't exist.
            // Our own value from before (e.g. this node restarted before it expired) is taken back.
            // A write that answers after the deadline would hand out a lease that is already lost, so it is not waited for
            var (result, sentAt) = await WriteOursAsync(0, Min(_operationTimeout, _ttl - _margin), CancellationToken.None)
                .ConfigureAwait(false);

            if (!result.Successful)
                return null;

            var held = new Held(result.Current!.Index, sentAt + _ttl - _margin, new CancellationTokenSource());

            // Published before the attempt is cleared, so a later attempt sees that the lease is held.
            // A state past its deadline that the heartbeat hasn't cleared yet is replaced: its heartbeat stops, and
            // its CAS fails, so it can't report this new holding as lost
            Interlocked.Exchange(ref _held, held)?.Heartbeat.Cancel();
            return held;
        }

        // Refreshes the lease every heartbeat-interval while it is held. A failed write is retried at the next interval,
        // until the deadline passes. Ends when the lease is lost, released, or the actor system terminates
        private async Task HeartbeatAsync(Held held)
        {
            // One "stop" signal for two reasons: Release was called, or the ActorSystem is shutting down
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(held.Heartbeat.Token, _stopped.Token);

            // Remembers the last failure, so if we give up we can say why
            Exception? lastError = null;

            // Repeat until the lease ends
            while (true)
            {
                try
                {
                    // Sleep heartbeat-interval, or less if the deadline is closer.
                    // Every wait ends by the deadline: the owner never claims the lease after it
                    await Task.Delay(Min(_interval, TimeLeft(held)), stop.Token).ConfigureAwait(false);

                    // How much time is left before we must give up
                    var left = TimeLeft(held);

                    // No time left: we couldn't refresh in time
                    if (left == TimeSpan.Zero)
                    {
                        // Give the lease up and tell Akka why (the last error, or "not refreshed in time")
                        LoseLease(held, lastError ?? new LeaseTimeoutException(
                            $"Lease [{Settings.LeaseName}] for [{Settings.OwnerName}] was not refreshed in time"));
                        return;
                    }

                    // Write our lease again with our index: this moves @expires to heartbeat-timeout from now.
                    // Wait at most lease-operation-timeout, and never past the deadline
                    var (result, sentAt) = await WriteOursAsync(held.Index, Min(_operationTimeout, left), stop.Token)
                        .ConfigureAwait(false);

                    // RavenDB said no: the lease is not ours anymore
                    if (!result.Successful)
                    {
                        // Another owner has it -> tell Akka null. The value is gone (removed by someone, or swept after
                        // it expired) -> tell Akka a LeaseException
                        LoseLease(held, result.Current is null
                            ? new LeaseException($"Lease [{Settings.LeaseName}] for [{Settings.OwnerName}] no longer exists")
                            : null);
                        return;
                    }

                    // RavenDB said yes: new index, and a new deadline (write time + heartbeat-timeout - margin)
                    var next = new Held(result.Current!.Index, sentAt + _ttl - _margin, held.Heartbeat);

                    // Save the new state, but only if Release didn't clear it while we were writing
                    if (Interlocked.CompareExchange(ref _held, next, held) != held)
                        return;

                    // From now on, work with the new state
                    held = next;

                    // We're healthy again: forget the old error
                    lastError = null;
                }
                catch (Exception e)
                {
                    // The stop signal (Release or shutdown): leave quietly
                    if (stop.IsCancellationRequested)
                        return;

                    // A real error (RavenDB down, timeout): remember it, log it, try again next round
                    lastError = e;
                    _log.Warning(e, "Failed to refresh lease [{0}] for [{1}], retrying for {2}",
                        Settings.LeaseName, Settings.OwnerName, TimeLeft(held));
                }
            }
        }

        // Time until the owner stops claiming the lease, zero once it has passed
        private static TimeSpan TimeLeft(Held held)
        {
            var left = held.ValidUntil - Clock.Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        // Held and before its deadline: no other owner can have taken it
        private static bool IsValid(Held? held) => held != null && Clock.Elapsed < held.ValidUntil;

        private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

        // The lease is no longer ours: clear the state and tell the owner of the callback
        private void LoseLease(Held held, Exception? cause)
        {
            // Fails when Release took the lease meanwhile: then nobody needs to be told
            if (Interlocked.CompareExchange(ref _held, null, held) != held)
                return;

            _log.Warning("Lease [{0}] for [{1}] was lost: {2}", Settings.LeaseName, Settings.OwnerName,
                cause?.Message ?? "another owner has it");

            try
            {
                // Akka passes null when another owner has the lease
                Volatile.Read(ref _onLost)?.Invoke(cause!);
            }
            catch (Exception e)
            {
                _log.Error(e, "Lease lost callback of [{0}] for [{1}] failed", Settings.LeaseName, Settings.OwnerName);
            }
        }

        // Writes our lease with the expected index. When it is rejected because the value is ours with another index,
        // writes again with that index: an earlier write may have timed out here and still been applied, or this node
        // restarted before its old value expired. Both writes together take at most the timeout
        private async Task<(LeaseWriteResult Result, TimeSpan SentAt)> WriteOursAsync(long expectedIndex, TimeSpan timeout,
            CancellationToken token)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            cts.CancelAfter(timeout);

            var (result, sentAt) = await WriteAsync(expectedIndex, cts.Token).ConfigureAwait(false);

            if (!result.Successful && result.Current is { } current && current.Owner == Settings.OwnerName)
                (result, sentAt) = await WriteAsync(current.Index, cts.Token).ConfigureAwait(false);

            return (result, sentAt);
        }

        // One conditional write of our lease, which moves its expiration to now + heartbeat-timeout.
        // Also returns the monotonic time just before the call: the deadline counts from it, so it is never later than
        // the expiration RavenDB applies
        private async Task<(LeaseWriteResult Result, TimeSpan SentAt)> WriteAsync(long expectedIndex, CancellationToken token)
        {
            var sentAt = Clock.Elapsed;
            var result = await _api.WriteAsync(Settings.LeaseName, Settings.OwnerName, expectedIndex, DateTime.UtcNow + _ttl, token)
                .ConfigureAwait(false);
            return (result, sentAt);
        }

        /// <summary>
        /// Releases the lease, so another owner can acquire it at once. Returns <c>true</c> also when the lease is not
        /// held, or is no longer ours. When RavenDB can't be reached the call fails with a <see cref="LeaseException"/>,
        /// and the lease is freed when it expires.
        /// </summary>
        public override async Task<bool> Release()
        {
            // An acquire in progress may take the lease right after this call: wait for it, so its lease is released too
            if (Volatile.Read(ref _acquiring) is { } acquiring)
            {
                try
                {
                    await acquiring.ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // The acquire failed: it took nothing to release, and its caller gets the error
                }
            }

            // Published before the state is taken, so an acquire that finds the lease not held also finds this release
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var previous = Interlocked.Exchange(ref _releasing, done.Task);
            try
            {
                return await ReleaseHeldAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is not LeaseException)
            {
                throw new LeaseException($"Failed to release lease [{Settings.LeaseName}] for [{Settings.OwnerName}]: {e.Message}", e);
            }
            finally
            {
                // A concurrent release replaced the previous one: this one ends after it, so waiting for it covers both
                if (previous != null)
                    await previous.ConfigureAwait(false);

                _ = Interlocked.CompareExchange(ref _releasing, null, done.Task);
                done.SetResult(true);
            }
        }

        private async Task<bool> ReleaseHeldAsync()
        {
            // Take the state: from now on CheckLease is false, and the heartbeat can't save a new state
            var held = Interlocked.Exchange(ref _held, null);
            if (held == null)
            {
                _log.Info("Lease [{0}] for [{1}] is not held, nothing to release", Settings.LeaseName, Settings.OwnerName);
                return true;
            }

            // Stop the heartbeat
            held.Heartbeat.Cancel();

            // Delete the value with our index
            using var cts = new CancellationTokenSource(_operationTimeout);
            var result = await _api.DeleteAsync(Settings.LeaseName, held.Index, cts.Token).ConfigureAwait(false);

            // A heartbeat write that was in flight may have moved the index: the value is still ours, delete it with its index
            if (!result.Successful && result.Current is { } current && current.Owner == Settings.OwnerName)
                result = await _api.DeleteAsync(Settings.LeaseName, current.Index, cts.Token).ConfigureAwait(false);

            // Not deleted: the value is gone already, or another owner has it. Either way it is not ours
            if (!result.Successful)
                _log.Info("Lease [{0}] for [{1}] was no longer ours when released", Settings.LeaseName, Settings.OwnerName);

            return true;
        }

        /// <summary>
        /// Returns <c>true</c> only while the lease is held and its last refresh is recent enough that no other owner
        /// can have taken it. Answered from local state, without a call to RavenDB.
        /// </summary>
        public override bool CheckLease()
        {
            // The heartbeat replaces the state on another thread
            return IsValid(Volatile.Read(ref _held));
        }
    }
}

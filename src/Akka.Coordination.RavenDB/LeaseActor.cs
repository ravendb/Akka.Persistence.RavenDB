// Based on the LeaseActor of Akka.Coordination.Azure (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0, adapted to RavenDB compare-exchange values.

using Akka.Actor;
using Akka.Coordination.RavenDb.Api;
using Akka.Event;
using Akka.Util;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Owns one lease for one owner. Every operation on the lease goes through this actor, so operations never overlap.
    /// </summary>
    internal sealed class LeaseActor : FSM<LeaseActor.IState, LeaseActor.IData>, IWithTimers, IWithUnboundedStash
    {
        #region States

        public interface IState { }

        public sealed class Idle : IState
        {
            public static readonly Idle Instance = new();
            private Idle() { }
        }

        public sealed class PendingRead : IState
        {
            public static readonly PendingRead Instance = new();
            private PendingRead() { }
        }

        public sealed class Granting : IState
        {
            public static readonly Granting Instance = new();
            private Granting() { }
        }

        public sealed class Granted : IState
        {
            public static readonly Granted Instance = new();
            private Granted() { }
        }

        public sealed class Releasing : IState
        {
            public static readonly Releasing Instance = new();
            private Releasing() { }
        }

        #endregion

        #region State data

        public interface IData { }

        // The lease must be read before trying to take it
        public sealed class ReadRequired : IData
        {
            public static readonly ReadRequired Instance = new();
            private ReadRequired() { }
        }

        // This actor deleted the lease, so the next acquire can create it (index 0) without reading it first
        public sealed class LeaseDeleted : IData
        {
            public static readonly LeaseDeleted Instance = new();
            private LeaseDeleted() { }
        }

        public interface IReplyRequired : IData
        {
            IActorRef ReplyTo { get; }
        }

        // Waiting for the read that starts an acquire
        public sealed class PendingReadData : IReplyRequired
        {
            public PendingReadData(IActorRef replyTo, Action<Exception?> leaseLostCallback)
            {
                ReplyTo = replyTo;
                LeaseLostCallback = leaseLostCallback;
            }

            public IActorRef ReplyTo { get; }
            public Action<Exception?> LeaseLostCallback { get; }
        }

        // Waiting for a write (acquire) or a delete (release) that used the given index
        public sealed class OperationInProgress : IReplyRequired
        {
            public OperationInProgress(IActorRef replyTo, long index, Action<Exception?> leaseLostCallback, DateTime? operationStartTime = null)
            {
                ReplyTo = replyTo;
                Index = index;
                LeaseLostCallback = leaseLostCallback;
                OperationStartTime = operationStartTime ?? DateTime.UtcNow;
            }

            public IActorRef ReplyTo { get; }
            public long Index { get; }
            public Action<Exception?> LeaseLostCallback { get; }
            public DateTime OperationStartTime { get; }

            public override string ToString() => $"OperationInProgress(ReplyTo: {ReplyTo}, Index: {Index}, OperationStartTime: {OperationStartTime:O})";
        }

        // The lease is ours; Index is the compare-exchange index of our last successful write
        public sealed class GrantedIndex : IData
        {
            public GrantedIndex(long index, Action<Exception?> leaseLostCallback, DateTime? lastSuccessfulHeartbeat = null)
            {
                Index = index;
                LeaseLostCallback = leaseLostCallback;
                LastSuccessfulHeartbeat = lastSuccessfulHeartbeat ?? DateTime.UtcNow;
            }

            public long Index { get; }
            public Action<Exception?> LeaseLostCallback { get; }
            public DateTime LastSuccessfulHeartbeat { get; }

            public GrantedIndex Copy(long? index = null, Action<Exception?>? leaseLostCallback = null, DateTime? lastSuccessfulHeartbeat = null)
                => new(
                    index ?? Index,
                    leaseLostCallback ?? LeaseLostCallback,
                    lastSuccessfulHeartbeat ?? LastSuccessfulHeartbeat);
        }

        #endregion

        #region Commands

        public interface ICommand { }

        public sealed class Acquire : ICommand
        {
            public Acquire(Action<Exception?>? leaseLostCallback = null)
            {
                LeaseLostCallback = leaseLostCallback ?? (_ => { });
            }

            public Action<Exception?> LeaseLostCallback { get; }
        }

        public sealed class Release : ICommand
        {
            public static readonly Release Instance = new();
            private Release() { }
        }

        // Results of the RavenDB calls, sent by the actor to itself

        public sealed class ReadResponse : ICommand
        {
            public ReadResponse(LeaseResource? lease)
            {
                Lease = lease;
            }

            // Null when the lease does not exist
            public LeaseResource? Lease { get; }
        }

        public sealed class WriteResponse : ICommand
        {
            public WriteResponse(LeaseWriteResult result)
            {
                Result = result;
            }

            public LeaseWriteResult Result { get; }
        }

        public sealed class DeleteResponse : ICommand
        {
            public DeleteResponse(bool deleted)
            {
                Deleted = deleted;
            }

            public bool Deleted { get; }
        }

        public sealed class Heartbeat : ICommand
        {
            public static readonly Heartbeat Instance = new();
            private Heartbeat() { }
        }

        #endregion

        #region Responses

        public interface IResponse { }

        public sealed class LeaseAcquired : IResponse
        {
            public static readonly LeaseAcquired Instance = new();
            private LeaseAcquired() { }
        }

        public sealed class LeaseTaken : IResponse
        {
            public static readonly LeaseTaken Instance = new();
            private LeaseTaken() { }
        }

        public sealed class LeaseReleased : IResponse, IDeadLetterSuppression
        {
            public static readonly LeaseReleased Instance = new();
            private LeaseReleased() { }
        }

        public sealed class InvalidReleaseRequest : IResponse, IDeadLetterSuppression
        {
            public static readonly InvalidReleaseRequest Instance = new();
            private InvalidReleaseRequest() { }
        }

        #endregion

        public static Props Props(IRavenDbLeaseApi api, LeaseSettings settings, AtomicBoolean granted)
            => Actor.Props.Create(() => new LeaseActor(api, settings, granted));

        private const string HeartbeatTimerKey = "heartbeat";

        private readonly IRavenDbLeaseApi _api;
        private readonly string _leaseName;
        private readonly string _ownerName;
        private readonly AtomicBoolean _granted;
        private readonly TimeoutSettings _timeoutSettings;
        private readonly TimeSpan _timeoutOffset;
        private readonly TimeSpan _requestTimeout;
        private readonly ILoggingAdapter _log;

        // True while a heartbeat write is in flight in Granted; a Release waits for its answer
        private bool _heartbeatInFlight;

        public LeaseActor(IRavenDbLeaseApi api, LeaseSettings settings, AtomicBoolean granted)
        {
            _api = api;
            _leaseName = settings.LeaseName;
            _ownerName = settings.OwnerName;
            _granted = granted;
            _timeoutSettings = settings.TimeoutSettings;

            // Another owner may take the lease once its time is older than this; the holder gives up one interval earlier
            _timeoutOffset = _timeoutSettings.HeartbeatTimeout - new TimeSpan(2 * _timeoutSettings.HeartbeatInterval.Ticks);

            // An acquire may need two calls (read and write), so each call gets 2/5 of the operation timeout
            _requestTimeout = new TimeSpan(_timeoutSettings.OperationTimeout.Ticks * 2 / 5);

            _log = Context.GetLogger();

            StartWith(Idle.Instance, ReadRequired.Instance);

            When(Idle.Instance, HandleIdle);
            When(PendingRead.Instance, HandlePendingRead);
            When(Granting.Instance, HandleGranting);
            When(Granted.Instance, HandleGranted);
            When(Releasing.Instance, HandleReleasing);
            WhenUnhandled(HandleUnhandled);

            OnTransition((from, to) =>
            {
                if (to is Granted)
                {
                    _granted.GetAndSet(true);
                    StartHeartbeatTimer();
                }
                else if (from is Granted)
                {
                    _granted.GetAndSet(false);
                    Timers.Cancel(HeartbeatTimerKey);
                }
            });

            Initialize();
        }

        public ITimerScheduler Timers { get; set; } = null!;

        public IStash Stash { get; set; } = null!;

        // Acquire: read the lease first (ReadRequired), or create it at once when this actor deleted it (LeaseDeleted)
        private State<IState, IData>? HandleIdle(Event<IData> evt)
        {
            // Idle handles only Acquire; any other message goes to HandleUnhandled
            if (evt.FsmEvent is not Acquire acquire)
                return null;

            switch (evt.StateData)
            {
                case ReadRequired:
                    Read();
                    return GoTo(PendingRead.Instance).Using(new PendingReadData(Sender, acquire.LeaseLostCallback));

                case LeaseDeleted:
                    return TryGetLease(0, Sender, acquire.LeaseLostCallback);

                default:
                    return null;
            }
        }

        // The read result: try to take the lease when it is free, expired or already ours; otherwise reply LeaseTaken
        private State<IState, IData>? HandlePendingRead(Event<IData> evt)
        {
            // PendingRead handles only the read result; a failed read goes to HandleUnhandled
            if (evt.FsmEvent is not ReadResponse response)
                return null;

            var data = (PendingReadData)evt.StateData;
            var lease = response.Lease;

            // The lease does not exist: create it
            if (lease is null)
                return TryGetLease(0, data.ReplyTo, data.LeaseLostCallback);

            var isOurs = string.Equals(lease.Owner, _ownerName, StringComparison.Ordinal);
            var timedOut = HasLeaseTimedOut(lease.Time);

            // Ours and still valid (e.g. after a restart): no write needed
            if (isOurs && timedOut == false)
            {
                data.ReplyTo.Tell(LeaseAcquired.Instance);
                return GoTo(Granted.Instance).Using(new GrantedIndex(lease.Index, data.LeaseLostCallback));
            }

            // Expired (ours or another owner's): take it with its current index
            if (timedOut)
            {
                if (isOurs == false)
                    _log.Warning("Lease {0} of owner {1} has expired, taking it over", _leaseName, lease.Owner);

                return TryGetLease(lease.Index, data.ReplyTo, data.LeaseLostCallback);
            }

            // Another owner holds it and it is still valid
            data.ReplyTo.Tell(LeaseTaken.Instance);
            return GoTo(Idle.Instance).Using(ReadRequired.Instance);
        }

        // The write result of an acquire: reply LeaseAcquired, retry when the lease was deleted meanwhile, or reply LeaseTaken
        private State<IState, IData>? HandleGranting(Event<IData> evt)
        {
            // Granting handles only the write result; a failed write goes to HandleUnhandled
            if (evt.FsmEvent is not WriteResponse response)
                return null;

            var data = (OperationInProgress)evt.StateData;
            var result = response.Result;

            if (result.Successful)
            {
                // The time on the lease is the time the write started: if the answer came too late,
                // the other nodes may see the lease as expired soon after we start using it
                var duration = DateTime.UtcNow - data.OperationStartTime;
                if (duration > TimeSpan.FromTicks(_timeoutSettings.HeartbeatTimeout.Ticks / 2))
                {
                    _log.Warning("Acquiring lease {0} took too long: {1} ms", _leaseName, duration.TotalMilliseconds);
                    data.ReplyTo.Tell(new Status.Failure(new LeaseTimeoutException(
                        $"Acquiring lease {_leaseName} took too long: {duration.TotalMilliseconds} ms")));
                    return GoTo(Idle.Instance).Using(ReadRequired.Instance);
                }

                data.ReplyTo.Tell(LeaseAcquired.Instance);
                return GoTo(Granted.Instance).Using(new GrantedIndex(result.Current!.Index, data.LeaseLostCallback));
            }

            // Rejected and the lease doesn't exist: it was deleted after we read it, so create it
            if (result.Current is null)
                return TryGetLease(0, data.ReplyTo, data.LeaseLostCallback);

            // Rejected because another owner took it first
            data.ReplyTo.Tell(LeaseTaken.Instance);
            return GoTo(Idle.Instance).Using(ReadRequired.Instance);
        }

        // Heartbeats, heartbeat results, Release and repeated Acquire while the lease is ours
        private State<IState, IData>? HandleGranted(Event<IData> evt)
        {
            var data = (GrantedIndex)evt.StateData;

            if (evt.FsmEvent is WriteResponse or Status.Failure)
            {
                // The heartbeat in flight has finished: a Release that waited for it runs next, in the state this answer leads to
                _heartbeatInFlight = false;
                Stash.UnstashAll();
            }

            switch (evt.FsmEvent)
            {
                case Heartbeat:
                    // Writing our name again with our index refreshes the time; the timer restarts after the answer
                    _heartbeatInFlight = true;
                    Write(data.Index);
                    return Stay();

                case WriteResponse { Result.Successful: true } response:
                    StartHeartbeatTimer();
                    return Stay().Using(data.Copy(index: response.Result.Current!.Index, lastSuccessfulHeartbeat: DateTime.UtcNow));

                case WriteResponse { Result.Current: { } current } when string.Equals(current.Owner, _ownerName, StringComparison.Ordinal):
                    // Our previous heartbeat was applied but its answer was lost (e.g. timed out), so this one used an old index.
                    // The lease is still ours; the others count its expiry from the time on it, so we do the same
                    _log.Warning("Heartbeat of lease {0} used an old index {1}; continuing with index {2}", _leaseName, data.Index, current.Index);
                    StartHeartbeatTimer();
                    return Stay().Using(data.Copy(index: current.Index, lastSuccessfulHeartbeat: current.Time.UtcDateTime));

                case WriteResponse response:
                    // Another owner took the lease, or it was deleted
                    _log.Warning("Lease {0} was lost: {1}", _leaseName, response.Result);
                    return LeaseLost(data, null);

                case Status.Failure failure:
                    if (CanRetryHeartbeat(data))
                    {
                        _log.Warning(failure.Cause, "Heartbeat of lease {0} failed; retrying while the lease is still valid", _leaseName);
                        StartHeartbeatTimer();
                        return Stay();
                    }

                    _log.Warning(failure.Cause, "Heartbeat of lease {0} failed for too long; the lease is lost", _leaseName);
                    return LeaseLost(data, failure.Cause);

                case Release when _heartbeatInFlight:
                    // The heartbeat may change the index before a delete with the current one arrives, so the delete would fail
                    Stash.Stash();
                    return Stay();

                case Release:
                    Delete(data.Index);
                    return GoTo(Releasing.Instance).Using(new OperationInProgress(Sender, data.Index, data.LeaseLostCallback));

                case Acquire acquire:
                    // Already ours: answer at once and keep the newest callback
                    Sender.Tell(LeaseAcquired.Instance);
                    return Stay().Using(data.Copy(leaseLostCallback: acquire.LeaseLostCallback));

                default:
                    return null;
            }
        }

        // The delete result of a release: always reply LeaseReleased
        private State<IState, IData>? HandleReleasing(Event<IData> evt)
        {
            // Releasing handles only the delete result; a failed delete goes to HandleUnhandled
            if (evt.FsmEvent is not DeleteResponse response)
                return null;

            var data = (OperationInProgress)evt.StateData;

            // The lease is not ours either way, so the release always succeeds for the user
            data.ReplyTo.Tell(LeaseReleased.Instance);

            if (response.Deleted)
                return GoTo(Idle.Instance).Using(LeaseDeleted.Instance);

            // The lease changed after our last write (e.g. another owner took it after it expired), so nothing was deleted
            _log.Warning("Lease {0} was not deleted on release: it changed after index {1}", _leaseName, data.Index);
            return GoTo(Idle.Instance).Using(ReadRequired.Instance);
        }

        private State<IState, IData>? HandleUnhandled(Event<IData> evt)
        {
            switch (evt.FsmEvent)
            {
                case Acquire:
                    _log.Info("Acquire request for owner [{0}] lease [{1}] while a previous acquire or release is still in progress. Current state: {2}",
                        _ownerName, _leaseName, StateName);
                    return Stay();

                case Release:
                    _log.Info("Release request for owner [{0}] lease [{1}] while a previous acquire or release is still in progress. Current state: {2}",
                        _ownerName, _leaseName, StateName);
                    Sender.Tell(InvalidReleaseRequest.Instance);
                    return Stay();

                case Status.Failure failure when evt.StateData is IReplyRequired replyRequired:
                    _log.Warning(failure.Cause, "Failure communicating with RavenDB for owner [{0}] lease [{1}]. Current state: {2}",
                        _ownerName, _leaseName, StateName);
                    replyRequired.ReplyTo.Tell(new Status.Failure(failure.Cause));
                    return GoTo(Idle.Instance).Using(ReadRequired.Instance);

                default:
                    return null;
            }
        }

        // Writes this owner with the expected index and moves to Granting, which handles the result
        private State<IState, IData> TryGetLease(long index, IActorRef replyTo, Action<Exception?> leaseLostCallback)
        {
            Write(index);
            return GoTo(Granting.Instance).Using(new OperationInProgress(replyTo, index, leaseLostCallback));
        }

        // Clears the granted flag, notifies the lease user and goes back to Idle
        private State<IState, IData> LeaseLost(GrantedIndex data, Exception? cause)
        {
            _granted.GetAndSet(false);
            try
            {
                data.LeaseLostCallback(cause);
            }
            catch (Exception e)
            {
                _log.Warning(e, "Lease lost callback threw an exception");
                throw;
            }

            return GoTo(Idle.Instance).Using(ReadRequired.Instance);
        }

        // True when the owner of a lease written at the given time has stopped heartbeating long enough to lose it
        private bool HasLeaseTimedOut(DateTimeOffset leaseTime)
            => DateTimeOffset.UtcNow > leaseTime + _timeoutOffset;

        // True while a failed heartbeat can still be retried before another owner may take the lease
        private bool CanRetryHeartbeat(GrantedIndex data)
            => DateTime.UtcNow - data.LastSuccessfulHeartbeat < _timeoutOffset - _timeoutSettings.HeartbeatInterval;

        private void StartHeartbeatTimer()
            => Timers.StartSingleTimer(HeartbeatTimerKey, Heartbeat.Instance, _timeoutSettings.HeartbeatInterval);

        // The RavenDB calls; each result (or Status.Failure) comes back to this actor as a message

        private void Read()
            => WithRequestTimeout(token => _api.ReadAsync(_leaseName, token))
                .PipeTo(Self, success: lease => new ReadResponse(lease));

        private void Write(long expectedIndex)
            => WithRequestTimeout(token => _api.WriteAsync(_leaseName, _ownerName, expectedIndex, token))
                .PipeTo(Self, success: result => new WriteResponse(result));

        private void Delete(long expectedIndex)
            => WithRequestTimeout(token => _api.DeleteAsync(_leaseName, expectedIndex, token))
                .PipeTo(Self, success: deleted => new DeleteResponse(deleted));

        private async Task<T> WithRequestTimeout<T>(Func<CancellationToken, Task<T>> operation)
        {
            using var cts = new CancellationTokenSource(_requestTimeout);
            return await operation(cts.Token).ConfigureAwait(false);
        }
    }
}

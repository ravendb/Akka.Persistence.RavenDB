// Based on RedisDiscoveryGuardian from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using Akka.Actor;
using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Asks the guardian to remove this node's document and stop. The guardian replies with <see cref="Done"/>.
    /// </summary>
    internal sealed class StopDiscovery
    {
        public static readonly StopDiscovery Instance = new();

        private StopDiscovery()
        {
        }
    }

    /// <summary>
    /// Owns the discovery's <see cref="IDocumentStore"/> and does all discovery operations: registers this node
    /// (then starts the <see cref="HeartbeatActor"/>), answers <see cref="Lookup"/> with the live nodes of the service
    /// (a list of <see cref="DiscoveryMember"/>), and removes this node on <see cref="StopDiscovery"/>.
    /// Registration is retried with a growing delay, each attempt limited by the operation timeout, so an unreachable
    /// RavenDB never blocks the actor system. A lookup is tried once: callers that ask while it runs wait for the same
    /// result, and when it fails they all get an empty list at once (the caller, such as Cluster Bootstrap, asks again).
    /// Lookups that arrive before the node is registered, or while it stops, are answered at once with an empty list.
    /// </summary>
    internal sealed class RavenDbDiscoveryGuardian : UntypedActor
    {
        private sealed class Start
        {
            public static readonly Start Instance = new();

            private Start()
            {
            }
        }

        // The removal of this node's document has finished (Cause is null on success)
        private sealed class Removed
        {
            public Removed(IActorRef replyTo, Exception? cause = null)
            {
                ReplyTo = replyTo;
                Cause = cause;
            }

            public IActorRef ReplyTo { get; }

            public Exception? Cause { get; }
        }

        private static readonly IReadOnlyList<DiscoveryMember> NoMembers = [];

        private readonly RavenDbDiscoverySettings _settings;
        private readonly TimeSpan _staleThreshold;
        private readonly IDocumentStore _store;
        private readonly RavenDbDiscoveryClient _client;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly ILoggingAdapter _log = Context.GetLogger();

        private int _retryCount;

        // Callers waiting for the lookup in flight; empty when no lookup runs
        private readonly List<IActorRef> _waitingCallers = [];

        public RavenDbDiscoveryGuardian(RavenDbDiscoverySettings settings)
        {
            _settings = settings;
            _staleThreshold = settings.EffectiveStaleTtlThreshold;

            // Initialize() does not connect, so an unreachable RavenDB does not fail the actor here
            _store = RavenDbDiscoveryStore.Create(settings);
            _client = new RavenDbDiscoveryClient(_store, settings, _log);
        }

        public static Props Props(RavenDbDiscoverySettings settings)
            => Akka.Actor.Props.Create(() => new RavenDbDiscoveryGuardian(settings)).WithDeploy(Deploy.Local);

        protected override void PreStart()
        {
            Become(Initializing);
            Self.Tell(Start.Instance);
        }

        protected override void PostStop()
        {
            // Cancels the operation in flight, then closes the connection
            _shutdownCts.Cancel();
            _shutdownCts.Dispose();
            _store.Dispose();
        }

        protected override void OnReceive(object message)
            => throw new InvalidOperationException("The guardian always runs in one of its states");

        private bool Initializing(object message)
        {
            switch (message)
            {
                case Start when _settings.ReadOnly:
                    _log.Debug("Read-only mode: this node is not registered");
                    Become(Running);
                    return true;

                case Start:
                    _retryCount = 0;
                    Register();
                    return true;

                case Status.Success:
                    _log.Debug("Registered this node as [{0}:{1}] of service [{2}]", _settings.HostName, _settings.Port, _settings.ServiceName);
                    Context.ActorOf(HeartbeatActor.Props(_settings, _client), "heartbeat");
                    Become(Running);
                    return true;

                case Status.Failure failure:
                    _log.Warning(failure.Cause, "Failed to register this node in RavenDB, retrying");
                    Register();
                    return true;

                case Lookup:
                    Sender.Tell(NoMembers);
                    return true;

                case StopDiscovery:
                    // Nothing was registered for sure; a document written by a registration in flight expires on its own
                    Sender.Tell(Done.Instance);
                    Context.Stop(Self);
                    return true;

                default:
                    return false;
            }
        }

        private bool Running(object message)
        {
            switch (message)
            {
                case Lookup lookup when lookup.ServiceName != _settings.ServiceName:
                    _log.Warning("Lookup for service [{0}] answered with an empty list: this discovery is configured for service [{1}]",
                        lookup.ServiceName, _settings.ServiceName);
                    Sender.Tell(NoMembers);
                    return true;

                case Lookup:
                    // Callers that ask while a lookup runs wait for its result instead of starting another one
                    _waitingCallers.Add(Sender);
                    if (_waitingCallers.Count == 1)
                        LookUp();
                    return true;

                case Status.Success success:
                    AnswerWaitingCallers(success.Status);
                    return true;

                case Status.Failure failure:
                    // Not retried here: the callers get an empty list now, and their next lookup tries again
                    _log.Warning(failure.Cause, "Failed to look up the nodes of service [{0}] in RavenDB", _settings.ServiceName);
                    AnswerWaitingCallers(NoMembers);
                    return true;

                case StopDiscovery when _settings.ReadOnly:
                    AnswerWaitingCallers(NoMembers);
                    Sender.Tell(Done.Instance);
                    Context.Stop(Self);
                    return true;

                case StopDiscovery:
                    // The result of a lookup in flight is ignored from now on, so its callers are answered now
                    AnswerWaitingCallers(NoMembers);
                    var replyTo = Sender;
                    RunAsync(TimeSpan.Zero, async token =>
                        {
                            await _client.RemoveSelfAsync(token).ConfigureAwait(false);
                            return Done.Instance;
                        })
                        .PipeTo(Self, success: _ => new Removed(replyTo), failure: e => new Removed(replyTo, e));
                    Become(Stopping);
                    return true;

                default:
                    return false;
            }
        }

        private bool Stopping(object message)
        {
            switch (message)
            {
                case Lookup:
                    Sender.Tell(NoMembers);
                    return true;

                case StopDiscovery:
                    Sender.Tell(Done.Instance);
                    return true;

                case Removed removed:
                    if (removed.Cause is null)
                        _log.Debug("Removed this node's discovery document");
                    else
                        _log.Warning(removed.Cause, "Failed to remove this node's discovery document; it expires after the ttl");

                    removed.ReplyTo.Tell(Done.Instance);
                    Context.Stop(Self);
                    return true;

                case Status.Success:
                case Status.Failure:
                    // The result of a lookup that was running when the stop arrived
                    return true;

                default:
                    return false;
            }
        }

        private void Register()
            => RunAsync(NextRetryDelay(), token => _client.GetOrCreateAsync(token)).PipeTo(Self);

        private void LookUp()
            => RunAsync(TimeSpan.Zero, token => _client.GetAllAsync(_staleThreshold, token)).PipeTo(Self);

        private void AnswerWaitingCallers(object answer)
        {
            foreach (var caller in _waitingCallers)
                caller.Tell(answer);

            _waitingCallers.Clear();
        }

        // The delay before each registration retry grows linearly (0, backoff, 2 x backoff, ...) up to the maximum
        private TimeSpan NextRetryDelay()
        {
            var delay = new TimeSpan(_settings.RetryBackoff.Ticks * _retryCount++);
            return delay < _settings.MaximumRetryBackoff ? delay : _settings.MaximumRetryBackoff;
        }

        // Waits for the delay, then runs the operation with the operation timeout. PipeTo turns an exception into Status.Failure.
        private async Task<Status> RunAsync<T>(TimeSpan delay, Func<CancellationToken, Task<T>> operation)
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, _shutdownCts.Token).ConfigureAwait(false);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            cts.CancelAfter(_settings.OperationTimeout);

            var result = await operation(cts.Token).ConfigureAwait(false);
            return new Status.Success(result);
        }
    }
}

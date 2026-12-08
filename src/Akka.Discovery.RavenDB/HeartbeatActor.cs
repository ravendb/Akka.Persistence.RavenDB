// Based on HeartbeatActor from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using Akka.Actor;
using Akka.Event;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Refreshes this node's discovery document every <see cref="RavenDbDiscoverySettings.TtlHeartbeatInterval"/>,
    /// so it does not expire while the node is alive. Started by the guardian after the node is registered.
    /// A failed refresh is not retried right away: the next tick tries again, so a RavenDB outage costs one call per interval.
    /// </summary>
    internal sealed class HeartbeatActor : UntypedActor, IWithTimers
    {
        private sealed class Heartbeat
        {
            public static readonly Heartbeat Instance = new();

            private Heartbeat()
            {
            }
        }

        private const string HeartbeatTimerKey = "heartbeat";

        private readonly RavenDbDiscoveryClient _client;
        private readonly TimeSpan _heartbeatInterval;
        private readonly TimeSpan _operationTimeout;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly ILoggingAdapter _log = Context.GetLogger();

        // True while a refresh is in flight; ticks that arrive meanwhile are skipped
        private bool _updating;

        public HeartbeatActor(RavenDbDiscoverySettings settings, RavenDbDiscoveryClient client)
        {
            _client = client;
            _heartbeatInterval = settings.TtlHeartbeatInterval;
            _operationTimeout = settings.OperationTimeout;
        }

        public ITimerScheduler Timers { get; set; } = null!;

        public static Props Props(RavenDbDiscoverySettings settings, RavenDbDiscoveryClient client)
            => Akka.Actor.Props.Create(() => new HeartbeatActor(settings, client)).WithDeploy(Deploy.Local);

        protected override void PreStart()
        {
            // The guardian has just written the document, so the first refresh is due after one interval
            Timers.StartPeriodicTimer(HeartbeatTimerKey, Heartbeat.Instance, _heartbeatInterval);
        }

        protected override void PostStop()
        {
            // Cancels a refresh in flight
            _shutdownCts.Cancel();
            _shutdownCts.Dispose();
        }

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case Heartbeat:
                    if (_updating)
                        return;

                    _updating = true;
                    UpdateAsync().PipeTo(Self);
                    break;

                case Status.Success:
                    _updating = false;
                    break;

                case Status.Failure failure:
                    _updating = false;
                    _log.Warning(failure.Cause, "Failed to refresh the discovery document, will retry in {0}", _heartbeatInterval);
                    break;

                default:
                    Unhandled(message);
                    break;
            }
        }

        // PipeTo turns an exception into Status.Failure
        private async Task<Status> UpdateAsync()
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            cts.CancelAfter(_operationTimeout);

            await _client.UpdateAsync(cts.Token).ConfigureAwait(false);
            return Status.Success.Instance;
        }
    }
}

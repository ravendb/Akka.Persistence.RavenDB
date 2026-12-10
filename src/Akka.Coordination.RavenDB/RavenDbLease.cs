// Based on the AzureLease of Akka.Coordination.Azure (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0, adapted to RavenDB compare-exchange values.

using Akka.Actor;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.Event;
using Akka.RavenDb.Common;
using Akka.Util;
using Akka.Util.Internal;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// A lease stored in RavenDB as a compare-exchange value. Configured in the <c>akka.coordination.lease.ravendb</c>
    /// section (see <see cref="DefaultConfiguration"/>) and created by Akka's <see cref="LeaseProvider"/>.
    /// </summary>
    public sealed class RavenDbLease : Lease
    {
        private static readonly AtomicCounter LeaseCounter = new(1);

        private readonly ILoggingAdapter _log;
        private readonly AtomicBoolean _granted = new();
        private readonly TimeSpan _timeout;
        private readonly IActorRef _leaseActor;
        private readonly object _acquireLock = new();
        private Task<bool>? _acquireTask;

        /// <summary>
        /// The default lease configuration (the <c>akka.coordination.lease.ravendb</c> section). Add it as a fallback
        /// to the actor system configuration, so the lease section has its <c>lease-class</c> and defaults.
        /// </summary>
        public static Config DefaultConfiguration
            => ConfigurationFactory.FromResource<RavenDbLease>("Akka.Coordination.RavenDb.reference.conf");

        /// <summary>
        /// Called by <see cref="LeaseProvider"/>.
        /// </summary>
        public RavenDbLease(LeaseSettings settings, ExtendedActorSystem system) : base(settings)
        {
            _log = Logging.GetLogger(system, GetType());
            _timeout = settings.TimeoutSettings.OperationTimeout;

            // Other owners may take the lease once its time is older than heartbeat-timeout - 2 x heartbeat-interval,
            // so the owner must refresh it more often than that to keep it
            var timeoutSettings = settings.TimeoutSettings;
            if (timeoutSettings.HeartbeatInterval.Ticks * 3 >= timeoutSettings.HeartbeatTimeout.Ticks)
                throw new ConfigurationException(
                    $"RavenDB lease setting 'heartbeat-interval' ({timeoutSettings.HeartbeatInterval}) must be less than a third of " +
                    $"'heartbeat-timeout' ({timeoutSettings.HeartbeatTimeout})");

            var store = GetStore(RavenDbLeaseSettings.Create(settings.LeaseConfig), RavenDbStores.Get(system));
            _leaseActor = system.SystemActorOf(
                LeaseActor.Props(new RavenDbLeaseApi(store), settings, _granted).WithDeploy(Deploy.Local),
                $"RavenDbLease{LeaseCounter.GetAndIncrement()}");

            _log.Debug("Started lease actor [{0}] for lease [{1}], owner [{2}]", _leaseActor, settings.LeaseName, settings.OwnerName);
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

        public override bool CheckLease() => _granted.Value;

        public override Task<bool> Acquire() => Acquire(null);

        /// <summary>
        /// Tries to acquire the lease. <paramref name="leaseLostCallback"/> is called when the lease is lost after it was
        /// acquired, with the cause, or <c>null</c> when another owner took it.
        /// A call made while another acquire is in progress shares that acquire's result, and its own callback is not used.
        /// Calling <see cref="Acquire(Action{Exception})"/> again after the lease is acquired replaces the callback.
        /// </summary>
        public override Task<bool> Acquire(Action<Exception>? leaseLostCallback)
        {
            lock (_acquireLock)
            {
                // The actor ignores an Acquire while another one is in progress, so concurrent callers share one task
                if (_acquireTask is not null)
                    return _acquireTask;

                var task = AcquireAsync(leaseLostCallback);
                _acquireTask = task;
                task.ContinueWith(_ =>
                {
                    lock (_acquireLock)
                    {
                        if (ReferenceEquals(_acquireTask, task))
                            _acquireTask = null;
                    }
                }, TaskContinuationOptions.ExecuteSynchronously);

                return task;
            }
        }

        private async Task<bool> AcquireAsync(Action<Exception>? leaseLostCallback)
        {
            // The callback gets null when the lease is lost to another owner (there is no exception to report)
            var callback = leaseLostCallback is null ? (Action<Exception?>?)null : cause => leaseLostCallback(cause!);

            var result = await AskAsync(new LeaseActor.Acquire(callback), "acquire").ConfigureAwait(false);
            return result switch
            {
                LeaseActor.LeaseAcquired => true,
                LeaseActor.LeaseTaken => false,
                _ => throw UnexpectedResponse(result, "acquire")
            };
        }

        public override async Task<bool> Release()
        {
            var result = await AskAsync(LeaseActor.Release.Instance, "release").ConfigureAwait(false);
            switch (result)
            {
                case LeaseActor.LeaseReleased:
                    return true;

                case LeaseActor.InvalidReleaseRequest:
                    _log.Info("Tried to release lease [{0}] for [{1}] while it is not acquired", Settings.LeaseName, Settings.OwnerName);
                    return true;

                default:
                    throw UnexpectedResponse(result, "release");
            }
        }

        private async Task<object> AskAsync(object message, string operation)
        {
            try
            {
                // A Status.Failure reply faults the task with its cause
                return await _leaseActor.Ask<object>(message, _timeout).ConfigureAwait(false);
            }
            catch (AskTimeoutException e)
            {
                throw new LeaseTimeoutException($"Timed out trying to {operation} lease [{Settings.LeaseName}] for [{Settings.OwnerName}]. It may still be taken.", e);
            }
            catch (LeaseException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new LeaseException($"Failed to {operation} lease [{Settings.LeaseName}] for [{Settings.OwnerName}]: {e.Message}", e);
            }
        }

        private LeaseException UnexpectedResponse(object result, string operation)
            => new($"Unexpected response while trying to {operation} lease [{Settings.LeaseName}] for [{Settings.OwnerName}]: [{result.GetType()}] {result}");
    }
}

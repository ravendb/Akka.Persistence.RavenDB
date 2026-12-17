using System.Diagnostics;
using Akka.Actor;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.RavenDb.Common;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// A lease stored in RavenDB as a compare-exchange value. Configured in the <c>akka.coordination.lease.ravendb</c>
    /// section (see <see cref="DefaultConfiguration"/>) and created by Akka's <see cref="LeaseProvider"/>.
    /// The RavenDB calls run in one actor, one message at a time, so Acquire, Release and the heartbeat never run at the same time.
    /// </summary>
    public sealed class RavenDbLease : Lease
    {
        // The monotonic clock for local deadlines: a change of the system clock doesn't move it. Shared with LeaseActor
        internal static readonly Stopwatch Clock = Stopwatch.StartNew();

        private static int _actorCount;

        private readonly IActorRef _actor;
        private readonly TimeSpan _askTimeout;

        // Until when the lease is safe to use, in Clock ticks; 0 when not held. Written only by the actor
        private long _validUntil;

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
            var timeouts = settings.TimeoutSettings;

            // The owner considers the lease lost at heartbeat-timeout after its last successful write, so at least two
            // more writes are tried before that: a single failed write never loses the lease
            if (timeouts.HeartbeatInterval.Ticks * 3 >= timeouts.HeartbeatTimeout.Ticks)
                throw new ConfigurationException(
                    $"RavenDB lease setting 'heartbeat-interval' ({timeouts.HeartbeatInterval}) must be less than a third of " +
                    $"'heartbeat-timeout' ({timeouts.HeartbeatTimeout})");

            api ??= new RavenDbLeaseApi(GetStore(RavenDbLeaseSettings.Create(settings.LeaseConfig), RavenDbStores.Get(system)));
            _askTimeout = timeouts.OperationTimeout;
            _actor = system.SystemActorOf(Props.Create(() => new LeaseActor(this, api)),
                $"ravendb-lease-{Interlocked.Increment(ref _actorCount)}");
        }

        public override Task<bool> Acquire() => Acquire(null);

        /// <summary>
        /// Tries to acquire the lease. <paramref name="leaseLostCallback"/> is called when the lease is lost after it was
        /// acquired, with the cause, or <c>null</c> when another owner took it.
        /// </summary>
        public override Task<bool> Acquire(Action<Exception>? leaseLostCallback) => AskAsync(new LeaseMessages.Acquire(leaseLostCallback));

        /// <summary>
        /// Releases the lease. A release sent while an acquire is in progress runs after it, and releases what it acquired.
        /// </summary>
        public override Task<bool> Release() => AskAsync(LeaseMessages.Release.Instance);

        /// <summary>
        /// Returns <c>true</c> only while the lease is held and its last refresh is recent enough that no other owner
        /// can have taken it. Answered from local state, without a call to RavenDB.
        /// </summary>
        public override bool CheckLease() => Clock.Elapsed.Ticks < Interlocked.Read(ref _validUntil);

        // Called by LeaseActor: until when CheckLease answers true, on Clock; TimeSpan.Zero when not held
        internal void SetValidUntil(TimeSpan validUntil) => Interlocked.Exchange(ref _validUntil, validUntil.Ticks);

        private async Task<bool> AskAsync(object message)
        {
            try
            {
                return await _actor.Ask<bool>(message, _askTimeout).ConfigureAwait(false);
            }
            catch (AskTimeoutException e)
            {
                throw new LeaseTimeoutException(
                    $"Lease [{Settings.LeaseName}] for [{Settings.OwnerName}] did not answer within {_askTimeout}", e);
            }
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
    }
}

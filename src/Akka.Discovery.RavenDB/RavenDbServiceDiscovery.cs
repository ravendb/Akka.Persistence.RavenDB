// Based on RedisServiceDiscovery from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using System.Collections.Immutable;
using Akka.Actor;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Akka.RavenDb.Common;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb
{
    // Inside Akka.Discovery, "Config" means the Akka.Discovery.Config namespace (the "config" discovery method)
    using Config = Akka.Configuration.Config;

    /// <summary>
    /// Service discovery on RavenDB: each node registers itself as a document and keeps it alive with heartbeats,
    /// and lookups return the live nodes of the service. Akka.NET creates it from the <c>class</c> setting of the
    /// discovery method (by default <c>akka.discovery.ravendb</c>).
    /// Creating it never connects to RavenDB, so an unreachable server does not fail the actor system: lookups return
    /// no targets until the node is registered.
    /// </summary>
    public sealed class RavenDbServiceDiscovery : ServiceDiscovery
    {
        // Each instance gets its own guardian, also when several discovery methods use this class in one actor system
        private static int _lastGuardianId;

        // How long the shutdown task waits for this node's document to be removed
        private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

        private readonly ILoggingAdapter _log;
        private readonly IActorRef _guardian;

        /// <summary>
        /// Creates the discovery from the <c>akka.discovery.ravendb</c> section.
        /// </summary>
        public RavenDbServiceDiscovery(ExtendedActorSystem system)
            : this(system, system.Settings.Config.GetConfig(RavenDbDiscoverySettings.ConfigPath))
        {
        }

        /// <summary>
        /// Creates the discovery from the section of a discovery method (called by Akka.NET).
        /// </summary>
        /// <exception cref="Akka.Configuration.ConfigurationException">When a setting is missing or invalid.</exception>
        public RavenDbServiceDiscovery(ExtendedActorSystem system, Config config)
        {
            _log = Logging.GetLogger(system, typeof(RavenDbServiceDiscovery));
            var settings = RavenDbDiscoverySettings.Create(system.Settings.Config, config);

            // Initialize() does not connect, so an unreachable RavenDB does not fail here
            var store = GetStore(settings, RavenDbStores.Get(system));

            var id = Interlocked.Increment(ref _lastGuardianId);
            _guardian = system.SystemActorOf(RavenDbDiscoveryGuardian.Props(settings, store), $"ravendb-discovery-guardian-{id}");

            // When the node leaves, remove its document so other nodes stop finding it at once
            CoordinatedShutdown.Get(system).AddTask(CoordinatedShutdown.PhaseClusterExiting, $"stop-ravendb-discovery-{id}", async () =>
            {
                try
                {
                    await _guardian.Ask<Done>(StopDiscovery.Instance, StopTimeout).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    // The document expires on its own after the ttl
                    _log.Warning(e, "Failed to remove this node's discovery document within {0}", StopTimeout);
                    _guardian.Tell(PoisonPill.Instance);
                }

                return Done.Instance;
            });

            _log.Debug("Started RavenDB discovery: {0}", settings);
        }

        private static IDocumentStore GetStore(RavenDbDiscoverySettings settings, RavenDbStores stores)
        {
            if (settings.StoreName is not null)
                return stores.GetStore(settings.StoreName);

            if (settings.DatabaseName is not null)
                return stores.GetStore(new RavenDbStoreSettings(settings.Urls, settings.DatabaseName, settings.CertificatePath));

            return stores.FindStore(RavenDbStoreSettings.DefaultStoreName)
                   ?? throw new ConfigurationException(
                       "RavenDB discovery has no connection: set 'store-name', or 'urls' and 'name', or configure the default store " +
                       $"'{RavenDbStoreSettings.ConfigPath}.{RavenDbStoreSettings.DefaultStoreName}'");
        }

        /// <summary>
        /// Returns the live nodes of the service: host, port and, when the host is an IP address, the address.
        /// Returns no targets when the lookup fails or does not finish within <paramref name="resolveTimeout"/>.
        /// </summary>
        public override async Task<Resolved> Lookup(Lookup lookup, TimeSpan resolveTimeout)
        {
            try
            {
                var members = await _guardian.Ask<IReadOnlyList<DiscoveryMember>>(lookup, resolveTimeout).ConfigureAwait(false);

                var targets = ImmutableList.CreateBuilder<ResolvedTarget>();
                foreach (var member in members)
                    targets.Add(new ResolvedTarget(member.Host, member.Port, member.GetAddress()));

                return new Resolved(lookup.ServiceName, targets.ToImmutable());
            }
            catch (Exception e)
            {
                _log.Warning(e, "Failed to look up the nodes of service [{0}]", lookup.ServiceName);
                return new Resolved(lookup.ServiceName, ImmutableList<ResolvedTarget>.Empty);
            }
        }
    }
}

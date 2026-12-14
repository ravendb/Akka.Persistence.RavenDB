using System.Collections.Immutable;
using Akka.Actor;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Api;
using Akka.Event;
using Akka.RavenDb.Common;
using Nito.AsyncEx;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb
{
    // Inside Akka.Discovery, "Config" means the Akka.Discovery.Config namespace (the "config" discovery method)
    using Config = Akka.Configuration.Config;

    /// <summary>
    /// Service discovery on RavenDB: each node writes its own document every <c>ttl-heartbeat-interval</c>, with
    /// <c>@expires</c> = now + <c>ttl</c>, and a lookup returns the nodes of the service whose document has not expired.
    /// Akka.NET creates it from the <c>class</c> setting of the discovery method (by default <c>akka.discovery.ravendb</c>).
    /// Creating it never waits for RavenDB, so an unreachable server does not fail the actor system: a failed write is
    /// tried again at the next heartbeat, and a failed lookup returns no targets.
    /// </summary>
    public sealed class RavenDbServiceDiscovery : ServiceDiscovery
    {
        // How long the shutdown task waits for the heartbeat to end and this node's document to be deleted
        // (less than the default timeout of the cluster-exiting phase, 10s)
        private static readonly TimeSpan RemoveTimeout = TimeSpan.FromSeconds(5);

        private readonly RavenDbDiscoverySettings _settings;
        private readonly IRavenDbDiscoveryApi _api;
        private readonly ILoggingAdapter _log;

        // Canceled when the node leaves or the actor system terminates: stops the heartbeat
        private readonly CancellationTokenSource _stopped = new();

        // The heartbeat loop, the only writer of this node's document. Completed in read-only mode
        private readonly Task _heartbeat = Task.CompletedTask;

        /// <summary>
        /// Creates the discovery from the section of a discovery method (called by Akka.NET).
        /// </summary>
        /// <exception cref="ConfigurationException">When a setting is missing or invalid.</exception>
        public RavenDbServiceDiscovery(ExtendedActorSystem system, Config config) : this(system, config, api: null)
        {
        }

        // The api is given by tests; otherwise it is created on the discovery's store
        internal RavenDbServiceDiscovery(ExtendedActorSystem system, Config config, IRavenDbDiscoveryApi? api)
        {
            _log = Logging.GetLogger(system, typeof(RavenDbServiceDiscovery));
            _settings = RavenDbDiscoverySettings.Create(system.Settings.Config, config);
            _api = api ?? new RavenDbDiscoveryApi(GetStore(_settings, RavenDbStores.Get(system)), _settings);

            system.WhenTerminated.ContinueWith(_ => _stopped.Cancel(), TaskContinuationOptions.ExecuteSynchronously);

            if (_settings.ReadOnly)
            {
                _log.Debug("Started RavenDB discovery in read-only mode: {0}", _settings);
                return;
            }

            // Task.Run: the first RavenDB call must not run on the thread that creates the discovery
            _heartbeat = Task.Run(HeartbeatAsync);

            // When the node leaves, delete its document so other nodes stop finding it at once
            CoordinatedShutdown.Get(system).AddTask(CoordinatedShutdown.PhaseClusterExiting, "remove-ravendb-discovery-member", RemoveAsync);

            _log.Debug("Started RavenDB discovery: {0}", _settings);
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
                using var timeout = new CancellationTokenSource(resolveTimeout);
                var lookingUp = _api.GetLiveAsync(lookup.ServiceName, timeout.Token);

                // WaitAsync: the client's first request to a server ignores the token until its own topology timeout
                ObserveFailure(lookingUp);
                var members = await lookingUp.WaitAsync(timeout.Token).ConfigureAwait(false);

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

        // Writes this node's document at once, then every heartbeat interval, until the node stops.
        // A failed write is not retried before the next interval: the document stays live until ttl after the last success
        private async Task HeartbeatAsync()
        {
            var stopped = _stopped.Token;

            while (stopped.IsCancellationRequested == false)
            {
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopped);
                    timeout.CancelAfter(_settings.OperationTimeout);
                    await _api.PutAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (Exception) when (stopped.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception e)
                {
                    _log.Warning(e, "Failed to write this node's discovery document, retrying in {0}", _settings.TtlHeartbeatInterval);
                }

                try
                {
                    await Task.Delay(_settings.TtlHeartbeatInterval, stopped).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }

        // The CoordinatedShutdown task: stops the heartbeat, waits for it, then deletes this node's document, all within
        // RemoveTimeout. A document that is not deleted (RavenDB unreachable, or a write still running at the timeout)
        // expires after the ttl, like the document of a crashed node
        private async Task<Done> RemoveAsync()
        {
            _stopped.Cancel();

            try
            {
                using var timeout = new CancellationTokenSource(RemoveTimeout);

                // The heartbeat is the only writer: once it ended, no write is sent after the delete.
                // WaitAsync: a write that ignores its token (the client's first request to a server) must not hold up the shutdown
                await _heartbeat.WaitAsync(timeout.Token).ConfigureAwait(false);

                var removing = _api.DeleteAsync(timeout.Token);
                ObserveFailure(removing);
                await removing.WaitAsync(timeout.Token).ConfigureAwait(false);

                _log.Debug("Removed this node's discovery document");
            }
            catch (Exception e)
            {
                _log.Warning(e, "Failed to remove this node's discovery document within {0}; it expires after the ttl", RemoveTimeout);
            }

            return Done.Instance;
        }

        // A task given up by WaitAsync may still fail later: observe it, so its exception is not reported as unobserved
        private static void ObserveFailure(Task task)
            => task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
    }
}

using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Http;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// The RavenDB document stores that the plugins of an actor system share, by store name.
    /// <para>
    /// A store comes from <see cref="RavenDbStoresSetup"/> (created by the application, never disposed here), or is created
    /// on first use from <c>akka.ravendb.stores.&lt;name&gt;</c> and disposed when the actor system terminates.
    /// Created stores use the RavenDB default conventions with <see cref="LoadBalanceBehavior.UseSessionContext"/>,
    /// and names with the same connection share one store, unless the setup changes the conventions of that name.
    /// </para>
    /// </summary>
    public sealed class RavenDbStores : IExtension
    {
        private readonly object _lock = new();
        private readonly Config _config;
        private readonly Dictionary<string, IDocumentStore> _appStores;
        private readonly Dictionary<string, Action<DocumentConventions>> _conventions;
        private readonly Dictionary<string, IDocumentStore> _byName = new(StringComparer.Ordinal);
        private readonly Dictionary<string, IDocumentStore> _byConnection = new(StringComparer.Ordinal);
        private readonly List<IDocumentStore> _ownedStores = new();
        private readonly ILoggingAdapter _log;
        private bool _terminated;

        internal RavenDbStores(ExtendedActorSystem system)
        {
            _config = system.Settings.Config;
            _log = Logging.GetLogger(system, typeof(RavenDbStores));

            // Copied, so changes to the setup after the actor system started have no effect
            var setup = system.Settings.Setup.Get<RavenDbStoresSetup>();
            _appStores = setup.HasValue
                ? setup.Value.Stores.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                : new Dictionary<string, IDocumentStore>(StringComparer.Ordinal);
            _conventions = setup.HasValue
                ? setup.Value.Conventions.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal)
                : new Dictionary<string, Action<DocumentConventions>>(StringComparer.Ordinal);

            foreach (var storeName in _appStores.Keys)
            {
                if (_config.HasPath(StorePath(storeName)))
                    throw new ConfigurationException($"RavenDB store '{storeName}' is defined twice: in '{StorePath(storeName)}' and in {nameof(RavenDbStoresSetup)}");
            }

            system.RegisterOnTermination(DisposeOwnedStores);
        }

        /// <summary>
        /// Gets the shared stores of the actor system.
        /// </summary>
        /// <exception cref="ConfigurationException">When a store of <see cref="RavenDbStoresSetup"/> is also configured in <c>akka.ravendb.stores</c>.</exception>
        public static RavenDbStores Get(ActorSystem system)
            => system.WithExtension<RavenDbStores, RavenDbStoresProvider>();

        /// <summary>
        /// Gets the store with the given name, creating it on first use.
        /// </summary>
        /// <param name="storeName">The store name, for example <see cref="RavenDbStoreSettings.DefaultStoreName"/>.</param>
        /// <exception cref="ConfigurationException">When no store has this name, or its configuration is invalid.</exception>
        /// <exception cref="ObjectDisposedException">When the actor system has terminated.</exception>
        public IDocumentStore GetStore(string storeName)
            => FindStore(storeName)
               ?? throw new ConfigurationException($"RavenDB store '{storeName}' is not configured: add '{StorePath(storeName)}' or pass the store in {nameof(RavenDbStoresSetup)}");

        /// <summary>
        /// Gets the store with the given name, creating it on first use.
        /// </summary>
        /// <param name="storeName">The store name, for example <see cref="RavenDbStoreSettings.DefaultStoreName"/>.</param>
        /// <returns>The store, or <c>null</c> when no store has this name.</returns>
        /// <exception cref="ConfigurationException">When the name is invalid, or the store's configuration is invalid.</exception>
        /// <exception cref="ObjectDisposedException">When the actor system has terminated.</exception>
        public IDocumentStore? FindStore(string storeName)
        {
            if (storeName is null)
                throw new ArgumentNullException(nameof(storeName));

            lock (_lock)
            {
                ThrowIfTerminated();

                if (_byName.TryGetValue(storeName, out var store))
                    return store;

                if (_appStores.TryGetValue(storeName, out store) == false)
                {
                    var settings = RavenDbStoreSettings.Get(_config, storeName);
                    if (settings is null)
                        return null;

                    store = _conventions.TryGetValue(storeName, out var configure)
                        ? CreateStore(settings, configure)
                        : GetOrCreateStore(settings);
                }

                _byName.Add(storeName, store);
                return store;
            }
        }

        /// <summary>
        /// Gets the store of a connection that a feature configures itself, creating it on first use.
        /// The store is shared with the store names that have the same connection and the default conventions.
        /// </summary>
        /// <exception cref="ObjectDisposedException">When the actor system has terminated.</exception>
        public IDocumentStore GetStore(RavenDbStoreSettings connection)
        {
            if (connection is null)
                throw new ArgumentNullException(nameof(connection));

            lock (_lock)
            {
                ThrowIfTerminated();
                return GetOrCreateStore(connection);
            }
        }

        private IDocumentStore GetOrCreateStore(RavenDbStoreSettings settings)
        {
            var key = ConnectionKey(settings);
            if (_byConnection.TryGetValue(key, out var store) == false)
            {
                store = CreateStore(settings, configure: null);
                _byConnection.Add(key, store);
            }

            return store;
        }

        // RavenDB database names are case-insensitive, and the order and trailing slashes of the URLs don't change the cluster
        private static string ConnectionKey(RavenDbStoreSettings settings)
        {
            var urls = new string[settings.Urls.Length];
            for (var i = 0; i < urls.Length; i++)
                urls[i] = settings.Urls[i].TrimEnd('/').ToLowerInvariant();

            Array.Sort(urls, StringComparer.Ordinal);
            return $"{string.Join(",", urls)}|{settings.DatabaseName.ToLowerInvariant()}|{settings.CertificatePath}";
        }

        private IDocumentStore CreateStore(RavenDbStoreSettings settings, Action<DocumentConventions>? configure)
        {
            var store = new DocumentStore
            {
                Urls = settings.Urls,
                Database = settings.DatabaseName,
                Certificate = settings.CertificatePath is null
                    ? null
                    : new X509Certificate2(settings.CertificatePath, Environment.GetEnvironmentVariable(RavenDbStoreSettings.CertificatePasswordVariable))
            };

            try
            {
                // Persistence pins each persistent actor to one node with the session context
                store.Conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
                configure?.Invoke(store.Conventions);
                store.Initialize();
            }
            catch
            {
                store.Dispose();
                throw;
            }

            _ownedStores.Add(store);
            return store;
        }

        private void ThrowIfTerminated()
        {
            if (_terminated)
                throw new ObjectDisposedException(nameof(RavenDbStores), "The actor system has terminated");
        }

        private void DisposeOwnedStores()
        {
            lock (_lock)
            {
                _terminated = true;
            }

            // No store is added after _terminated is set, so the list is read outside the lock
            foreach (var store in _ownedStores)
            {
                try
                {
                    store.Dispose();
                }
                catch (Exception e)
                {
                    // The other stores are still disposed
                    _log.Warning(e, "Failed to dispose the RavenDB store of database [{0}]", store.Database);
                }
            }
        }

        private static string StorePath(string storeName) => $"{RavenDbStoreSettings.ConfigPath}.{storeName}";
    }

    internal sealed class RavenDbStoresProvider : ExtensionIdProvider<RavenDbStores>
    {
        public override RavenDbStores CreateExtension(ExtendedActorSystem system) => new(system);
    }
}

using Akka.Actor.Setup;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// Shared RavenDB stores given in code when the actor system is created:
    /// stores the application creates itself, and conventions for stores created from <c>akka.ravendb.stores</c>.
    /// </summary>
    public sealed class RavenDbStoresSetup : Setup
    {
        private readonly Dictionary<string, IDocumentStore> _stores = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Action<DocumentConventions>> _conventions = new(StringComparer.Ordinal);

        internal IReadOnlyDictionary<string, IDocumentStore> Stores => _stores;

        internal IReadOnlyDictionary<string, Action<DocumentConventions>> Conventions => _conventions;

        /// <summary>
        /// Shares a store that the application created. The application initializes the store and disposes it
        /// after the actor system terminates; the plugins never dispose it.
        /// The store must not also be configured in <c>akka.ravendb.stores</c>.
        /// </summary>
        /// <param name="storeName">The store name: letters, digits, '-' and '_'.</param>
        /// <param name="store">The initialized store.</param>
        /// <returns>This setup.</returns>
        /// <exception cref="ArgumentException">When the name is invalid or already used in this setup.</exception>
        public RavenDbStoresSetup AddStore(string storeName, IDocumentStore store)
        {
            if (store is null)
                throw new ArgumentNullException(nameof(store));

            CheckNewName(storeName);
            _stores.Add(storeName, store);
            return this;
        }

        /// <summary>
        /// Changes the conventions of the store that is created from <c>akka.ravendb.stores.&lt;storeName&gt;</c>.
        /// The action runs after the default conventions are set, and before the store is initialized.
        /// That store is not shared with other store names that have the same connection.
        /// </summary>
        /// <param name="storeName">The store name: letters, digits, '-' and '_'.</param>
        /// <param name="configure">Changes the conventions.</param>
        /// <returns>This setup.</returns>
        /// <exception cref="ArgumentException">When the name is invalid or already used in this setup.</exception>
        public RavenDbStoresSetup ConfigureConventions(string storeName, Action<DocumentConventions> configure)
        {
            if (configure is null)
                throw new ArgumentNullException(nameof(configure));

            CheckNewName(storeName);
            _conventions.Add(storeName, configure);
            return this;
        }

        // A name gets either a store or conventions: the conventions of a store the application created are its own
        private void CheckNewName(string storeName)
        {
            if (RavenDbStoreSettings.IsValidStoreName(storeName) == false)
                throw new ArgumentException(RavenDbStoreSettings.InvalidStoreNameMessage(storeName), nameof(storeName));

            if (_stores.ContainsKey(storeName) || _conventions.ContainsKey(storeName))
                throw new ArgumentException($"RavenDB store '{storeName}' is already in this setup", nameof(storeName));
        }
    }
}

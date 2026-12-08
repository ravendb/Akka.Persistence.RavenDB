using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Keeps one <see cref="IDocumentStore"/> per connection (urls, database and certificate) for an actor system,
    /// so all its leases share it, and disposes them when the actor system terminates.
    /// </summary>
    internal sealed class RavenDbLeaseStores : IExtension
    {
        private readonly ConcurrentDictionary<string, Lazy<IDocumentStore>> _stores = new();

        public RavenDbLeaseStores(ActorSystem system)
        {
            system.RegisterOnTermination(DisposeAll);
        }

        public static RavenDbLeaseStores Get(ActorSystem system)
            => system.WithExtension<RavenDbLeaseStores, RavenDbLeaseStoresProvider>();

        public IDocumentStore GetStore(RavenDbLeaseSettings settings)
        {
            var key = $"{string.Join(",", settings.Urls)}|{settings.Name}|{settings.CertificatePath}";
            var store = _stores.GetOrAdd(key, _ => new Lazy<IDocumentStore>(() => CreateStore(settings)));
            try
            {
                return store.Value;
            }
            catch
            {
                // Lazy keeps the exception, so remove it: the next lease tries again (e.g. once the certificate is fixed)
                ((ICollection<KeyValuePair<string, Lazy<IDocumentStore>>>)_stores).Remove(new(key, store));
                throw;
            }
        }

        private static IDocumentStore CreateStore(RavenDbLeaseSettings settings)
        {
            var store = new DocumentStore
            {
                Urls = settings.Urls,
                Database = settings.Name,
                Certificate = settings.CertificatePath is null
                    ? null
                    : new X509Certificate2(settings.CertificatePath, Environment.GetEnvironmentVariable(RavenDbLeaseSettings.CertificatePasswordVariable))
            };

            return store.Initialize();
        }

        private void DisposeAll()
        {
            foreach (var store in _stores.Values)
            {
                if (store.IsValueCreated)
                    store.Value.Dispose();
            }
        }
    }

    internal sealed class RavenDbLeaseStoresProvider : ExtensionIdProvider<RavenDbLeaseStores>
    {
        public override RavenDbLeaseStores CreateExtension(ExtendedActorSystem system) => new(system);
    }
}

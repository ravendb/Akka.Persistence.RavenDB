using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.Coordination.RavenDb.Types;
using Akka.Persistence.RavenDb;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.CompareExchange;
using Raven.Embedded;
using Raven.TestDriver;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// Base class for tests that need RavenDB: an embedded server shared by all tests,
    /// and a new database for each <see cref="RavenTestDriver.GetDocumentStore"/> call (deleted when the store is disposed).
    /// </summary>
    public abstract class RavenDbTestBase : RavenTestDriver
    {
        static RavenDbTestBase()
        {
            ConfigureServer(new TestServerOptions
            {
                Licensing = new ServerOptions.LicensingOptions
                {
                    ThrowOnInvalidOrMissingLicense = false
                }
            });
        }

        protected IDocumentStore NewDatabase() => GetDocumentStore();

        // The connection of the persistence plugin, which the lease uses
        protected static Config PersistenceConnection(string url, string database)
            => ConfigurationFactory.ParseString($$"""
                akka.persistence.journal.ravendb {
                    urls = ["{{url}}"]
                    name = "{{database}}"
                }
                """).WithFallback(RavenDbPersistence.DefaultConfiguration());

        // An expiration far enough away that a lease written by a test never expires during it
        protected static DateTime ExpiresLater() => DateTime.UtcNow.AddMinutes(5);

        // The lease as RavenDB holds it now, or null when it doesn't exist
        private protected static async Task<LeaseResource?> ReadLeaseAsync(IDocumentStore store, string leaseName)
        {
            var stored = await store.Operations.SendAsync(
                new GetCompareExchangeValueOperation<LeaseBody>(RavenDbLeaseApi.KeyPrefix + leaseName));
            return stored is null ? null : new LeaseResource(stored.Value.Owner, stored.Index);
        }
    }
}

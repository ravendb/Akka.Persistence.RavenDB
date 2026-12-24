using Akka.Configuration;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.ServerWide.Operations;
using Raven.Embedded;
using Raven.TestDriver;

namespace Akka.Discovery.RavenDb.Tests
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

        protected static async Task<ExpirationConfiguration?> GetExpirationAsync(IDocumentStore store)
            => (await store.Maintenance.Server.SendAsync(new GetDatabaseRecordOperation(store.Database))).Expiration;

        /// <summary>
        /// Discovery settings from <paramref name="settings"/> (HOCON) and the defaults.
        /// </summary>
        protected static RavenDbDiscoverySettings CreateSettings(string settings = "")
            => RavenDbDiscoverySettings.Create(Akka.Configuration.Config.Empty, ConfigurationFactory.ParseString(settings));

        // The connection of the shared store, which the discovery uses
        protected static Akka.Configuration.Config SharedConnection(string url, string database)
            => ConfigurationFactory.ParseString($$"""
                akka.ravendb {
                    urls = ["{{url}}"]
                    name = "{{database}}"
                }
                """);
    }
}

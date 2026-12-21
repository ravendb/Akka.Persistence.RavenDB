using Akka.Configuration;
using Akka.Persistence.RavenDb;
using Raven.Client.Documents;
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

        /// <summary>
        /// Discovery settings from <paramref name="settings"/> (HOCON) and the defaults.
        /// </summary>
        protected static RavenDbDiscoverySettings CreateSettings(string settings = "")
            => RavenDbDiscoverySettings.Create(Akka.Configuration.Config.Empty, ConfigurationFactory.ParseString(settings));

        // The connection of the persistence plugin, which the discovery uses
        protected static Akka.Configuration.Config PersistenceConnection(string url, string database)
            => ConfigurationFactory.ParseString($$"""
                akka.persistence.journal.ravendb {
                    urls = ["{{url}}"]
                    name = "{{database}}"
                }
                """).WithFallback(RavenDbPersistence.DefaultConfiguration());
    }
}

using Akka.Configuration;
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
        /// Discovery settings for the database of <paramref name="store"/>, plus <paramref name="settings"/> (HOCON).
        /// </summary>
        protected static RavenDbDiscoverySettings CreateSettings(IDocumentStore store, string settings = "")
            => RavenDbDiscoverySettings.Create(Akka.Configuration.Config.Empty, ConfigurationFactory.ParseString($$"""
                urls = ["{{store.Urls[0]}}"]
                name = "{{store.Database}}"
                {{settings}}
                """));
    }
}

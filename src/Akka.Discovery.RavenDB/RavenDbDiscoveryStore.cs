using System.Security.Cryptography.X509Certificates;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Creates the <see cref="IDocumentStore"/> of the discovery. The caller owns the store and disposes it.
    /// </summary>
    internal static class RavenDbDiscoveryStore
    {
        /// <summary>
        /// Creates and initializes a store for the configured database. Does not connect to RavenDB.
        /// </summary>
        public static IDocumentStore Create(RavenDbDiscoverySettings settings)
        {
            var store = new DocumentStore
            {
                Urls = settings.Urls,
                Database = settings.DatabaseName,
                Certificate = settings.CertificatePath is null
                    ? null
                    : new X509Certificate2(settings.CertificatePath, Environment.GetEnvironmentVariable(RavenDbDiscoverySettings.CertificatePasswordVariable))
            };

            return store.Initialize();
        }
    }
}

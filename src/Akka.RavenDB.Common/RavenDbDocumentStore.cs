using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Configuration;
using Raven.Client.Documents;
using Raven.Client.Http;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// The one RavenDB document store that the plugins of an actor system share (persistence, lease and discovery).
    /// <para>
    /// The store is the application's, passed in <see cref="RavenDbDocumentStoreSetup"/> and never disposed here, or it is
    /// created on first use from the <c>akka.ravendb</c> section (<c>urls</c>, <c>name</c>, <c>certificate-path</c>) and disposed
    /// when the actor system terminates.
    /// </para>
    /// </summary>
    public sealed class RavenDbDocumentStore : IExtension
    {
        /// <summary>
        /// Path of the section that holds the connection of the shared store.
        /// </summary>
        public const string ConfigPath = "akka.ravendb";

        /// <summary>
        /// Name of the environment variable that holds the password of the client certificate.
        /// </summary>
        public const string CertificatePasswordVariable = "RAVEN_CERTIFICATE_PASSWORD";

        private readonly Lazy<DocumentStore>? _store;

        internal RavenDbDocumentStore(ExtendedActorSystem system)
        {
            var config = system.Settings.Config;
            var setup = system.Settings.Setup.Get<RavenDbDocumentStoreSetup>();
            if (setup.HasValue)
            {
                if (config.HasPath(ConfigPath))
                    throw new ConfigurationException($"The shared RavenDB store is configured twice: in '{ConfigPath}' and in {nameof(RavenDbDocumentStoreSetup)}");

                var appStore = setup.Value.Store;
                _store = new Lazy<DocumentStore>(() => appStore);
                return;
            }

            if (config.HasPath(ConfigPath) == false)
                return;

            var section = config.GetConfig(ConfigPath);

            var urls = section.GetStringList("urls")?.ToArray() ?? [];
            if (urls.Length == 0)
                throw new ConfigurationException($"RavenDB setting '{ConfigPath}.urls' must contain at least one URL");

            var databaseName = section.GetString("name");
            if (string.IsNullOrWhiteSpace(databaseName))
                throw new ConfigurationException($"RavenDB setting '{ConfigPath}.name' must be provided");

            var certificatePath = section.GetString("certificate-path");

            _store = new Lazy<DocumentStore>(() => CreateStore(urls, databaseName, certificatePath));
            system.RegisterOnTermination(() =>
            {
                if (_store.IsValueCreated)
                    _store.Value.Dispose();
            });
        }

        /// <summary>
        /// Gets the shared store of the actor system.
        /// </summary>
        /// <exception cref="ConfigurationException">When the connection in <c>akka.ravendb</c> is invalid, or the store is configured twice.</exception>
        public static RavenDbDocumentStore Get(ActorSystem system)
            => system.WithExtension<RavenDbDocumentStore, RavenDbDocumentStoreProvider>();

        /// <summary>
        /// True when the application passed a store or configured <c>akka.ravendb</c>.
        /// </summary>
        public bool IsConfigured => _store is not null;

        /// <summary>
        /// The shared store, created on first use.
        /// </summary>
        /// <exception cref="ConfigurationException">When no shared store is configured.</exception>
        public DocumentStore Store
            => _store?.Value ?? throw new ConfigurationException(
                $"RavenDB has no shared document store: configure '{ConfigPath}' or pass the store in {nameof(RavenDbDocumentStoreSetup)}");

        private static DocumentStore CreateStore(string[] urls, string databaseName, string? certificatePath)
        {
            var store = new DocumentStore
            {
                Urls = urls,
                Database = databaseName,
                Certificate = string.IsNullOrWhiteSpace(certificatePath)
                    ? null
                    : new X509Certificate2(certificatePath, Environment.GetEnvironmentVariable(CertificatePasswordVariable))
            };

            // The persistence plugin pins each persistent actor to one node with the session context
            store.Conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
            return (DocumentStore)store.Initialize();
        }
    }
}

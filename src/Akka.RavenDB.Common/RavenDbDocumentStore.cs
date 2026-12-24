using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.Http;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// The one RavenDB document store that the plugins of an actor system share (persistence, lease and discovery).
    /// <para>
    /// The store is created on first use and disposed when the actor system terminates. Its connection comes from the
    /// <c>akka.ravendb</c> section (<c>urls</c>, <c>name</c>, <c>certificate-path</c>, <c>http-version</c>,
    /// <c>disable-tcp-compression</c>), or from the application's store in <see cref="RavenDbDocumentStoreSetup"/>.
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

        // Limits how long an unreachable RavenDB can delay the application start
        private static readonly TimeSpan EnableExpirationTimeout = TimeSpan.FromSeconds(10);

        private readonly Lazy<DocumentStore>? _store;
        private readonly ILoggingAdapter _log;

        internal RavenDbDocumentStore(ExtendedActorSystem system)
        {
            _log = Logging.GetLogger(system, typeof(RavenDbDocumentStore));
            system.RegisterOnTermination(() =>
            {
                if (_store is { IsValueCreated: true })
                    _store.Value.Dispose();
            });

            var config = system.Settings.Config;
            var setup = system.Settings.Setup.Get<RavenDbDocumentStoreSetup>();
            if (setup.HasValue)
            {
                if (config.HasPath(ConfigPath))
                    throw new ConfigurationException($"The shared RavenDB store is configured twice: in '{ConfigPath}' and in {nameof(RavenDbDocumentStoreSetup)}");

                var appStore = setup.Value.Store;
                _store = new Lazy<DocumentStore>(() => CreateStore(appStore));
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

            // A setting that is not written keeps the client's own default, which depends on the platform
            var conventions = new DocumentConventions();
            if (section.HasPath("http-version"))
            {
                if (Version.TryParse(section.GetString("http-version"), out var httpVersion) == false)
                    throw new ConfigurationException($"RavenDB setting '{ConfigPath}.http-version' must be a version, for example 1.1");

                conventions.HttpVersion = httpVersion;
            }

            if (section.HasPath("disable-tcp-compression"))
                conventions.DisableTcpCompression = section.GetBoolean("disable-tcp-compression");

            _store = new Lazy<DocumentStore>(() => CreateStore(urls, databaseName, LoadCertificate(certificatePath), conventions));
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

        /// <summary>
        /// Enables document expiration on the default database of the store, with a delete frequency of 36 hours, when it is
        /// disabled or not configured. An enabled configuration is kept. The discovery needs expiration to delete the documents
        /// of nodes that stopped unexpectedly.
        /// <para>
        /// <c>WithRavenDbStore</c> of Akka.RavenDB.Common.Hosting calls this when the application starts. Without Akka.Hosting,
        /// call it after creating the actor system. When it fails or takes more than 10 seconds, a warning is logged and nothing is thrown.
        /// Does nothing when the store has no default database.
        /// </para>
        /// </summary>
        /// <exception cref="ConfigurationException">When no shared store is configured.</exception>
        public async Task EnableExpirationAsync()
        {
            var store = Store;

            // An application store may have no default database, when only persistence uses it with its own database
            if (string.IsNullOrWhiteSpace(store.Database))
                return;

            try
            {
                using var cts = new CancellationTokenSource();
                var enable = EnableExpirationAsync(store, cts.Token);

                // The client's first topology request ignores the token, so the wait needs its own limit
                if (await Task.WhenAny(enable, Task.Delay(EnableExpirationTimeout)).ConfigureAwait(false) != enable)
                {
                    cts.Cancel();
                    throw new TimeoutException($"RavenDB did not answer within {EnableExpirationTimeout}");
                }

                await enable.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _log.Warning(e, "Failed to enable document expiration on database {0}. Until it is enabled, the documents of discovery nodes that stopped unexpectedly are not deleted", store.Database);
            }
        }

        private static async Task EnableExpirationAsync(DocumentStore store, CancellationToken token)
        {
            if (await store.Maintenance.SendAsync(new IsExpirationEnabledOperation(), token).ConfigureAwait(false))
                return;

            // 36 hours is the shortest frequency that RavenDB accepts without a license
            var configuration = new ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 36 * 60 * 60 };
            await store.Maintenance.SendAsync(new ConfigureExpirationOperation(configuration), token).ConfigureAwait(false);
        }

        // Connects as the application's store does. Its other conventions could change the documents of the plugins, for example their field names
        private static DocumentStore CreateStore(IDocumentStore appStore)
        {
            var conventions = new DocumentConventions
            {
                HttpVersion = appStore.Conventions.HttpVersion,
                DisableTcpCompression = appStore.Conventions.DisableTcpCompression,
                DisableTopologyUpdates = appStore.Conventions.DisableTopologyUpdates,
                HttpClientType = appStore.Conventions.HttpClientType,
                CreateHttpClient = appStore.Conventions.CreateHttpClient,

                // The certificate belongs to the application
                DisposeCertificate = false
            };

            return CreateStore(appStore.Urls, appStore.Database, appStore.Certificate, conventions);
        }

        private static DocumentStore CreateStore(string[] urls, string? databaseName, X509Certificate2? certificate, DocumentConventions conventions)
        {
            // The persistence plugin pins each persistent actor to one node with the session context
            conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;

            var store = new DocumentStore
            {
                Urls = urls,
                Database = databaseName,
                Certificate = certificate,
                Conventions = conventions
            };

            return (DocumentStore)store.Initialize();
        }

        private static X509Certificate2? LoadCertificate(string? certificatePath)
        {
            return string.IsNullOrWhiteSpace(certificatePath)
                ? null
                : new X509Certificate2(certificatePath, Environment.GetEnvironmentVariable(CertificatePasswordVariable));
        }
    }
}

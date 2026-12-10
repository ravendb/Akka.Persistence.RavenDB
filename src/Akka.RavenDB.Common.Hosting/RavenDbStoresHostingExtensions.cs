using System.Text;
using Akka.Configuration;
using Akka.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;

namespace Akka.RavenDb.Common.Hosting
{
    /// <summary>
    /// Akka.Hosting extensions of the shared RavenDB document stores (<see cref="RavenDbStores"/>).
    /// </summary>
    public static class RavenDbStoresHostingExtensions
    {
        /// <summary>
        /// Adds the default shared store, which the plugins use when they configure neither a store name nor their own connection.
        /// The store is created on first use and disposed when the actor system terminates.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="urls">URLs of the RavenDB cluster.</param>
        /// <param name="databaseName">Name of the database.</param>
        /// <param name="certificatePath">Path of the client certificate, or <c>null</c> when the database is not secured.
        /// The password is read from the <c>RAVEN_CERTIFICATE_PASSWORD</c> environment variable.</param>
        /// <param name="configureConventions">Changes the conventions of the store, or <c>null</c> to keep the defaults.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        /// <exception cref="ArgumentException">When the connection is invalid, or the default store is already configured.</exception>
        public static AkkaConfigurationBuilder WithRavenDbStore(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            string? certificatePath = null,
            Action<DocumentConventions>? configureConventions = null)
            => builder.WithRavenDbStore(RavenDbStoreSettings.DefaultStoreName, urls, databaseName, certificatePath, configureConventions);

        /// <summary>
        /// Adds a named shared store. The store is created on first use and disposed when the actor system terminates.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="storeName">The store name: letters, digits, '-' and '_'.</param>
        /// <param name="urls">URLs of the RavenDB cluster.</param>
        /// <param name="databaseName">Name of the database.</param>
        /// <param name="certificatePath">Path of the client certificate, or <c>null</c> when the database is not secured.
        /// The password is read from the <c>RAVEN_CERTIFICATE_PASSWORD</c> environment variable.</param>
        /// <param name="configureConventions">Changes the conventions of the store, or <c>null</c> to keep the defaults.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        /// <exception cref="ArgumentException">When the connection is invalid, or a store with this name is already configured.</exception>
        /// <exception cref="ConfigurationException">When the store name is invalid.</exception>
        public static AkkaConfigurationBuilder WithRavenDbStore(
            this AkkaConfigurationBuilder builder,
            string storeName,
            string[] urls,
            string databaseName,
            string? certificatePath = null,
            Action<DocumentConventions>? configureConventions = null)
        {
            if (builder is null)
                throw new ArgumentNullException(nameof(builder));

            var settings = new RavenDbStoreSettings(urls, databaseName, certificatePath);
            CheckNotConfigured(builder, storeName);

            if (configureConventions is not null)
                GetOrAddSetup(builder).ConfigureConventions(storeName, configureConventions);

            var hocon = new StringBuilder()
                .AppendLine($"{RavenDbStoreSettings.ConfigPath}.{storeName} {{")
                .AppendLine($"urls = [{string.Join(",", settings.Urls.Select(url => url.ToHocon()))}]")
                .AppendLine($"name = {settings.DatabaseName.ToHocon()}");
            if (settings.CertificatePath is not null)
                hocon.AppendLine($"certificate-path = {settings.CertificatePath.ToHocon()}");
            hocon.AppendLine("}");

            builder.AddHocon(hocon.ToString(), HoconAddMode.Prepend);
            return builder;
        }

        /// <summary>
        /// Shares a store that the application created as the default store. The application initializes the store and
        /// disposes it after the actor system terminates; the plugins never dispose it.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="store">The initialized store.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        /// <exception cref="ArgumentException">When the default store is already configured.</exception>
        public static AkkaConfigurationBuilder WithRavenDbStore(this AkkaConfigurationBuilder builder, IDocumentStore store)
            => builder.WithRavenDbStore(RavenDbStoreSettings.DefaultStoreName, store);

        /// <summary>
        /// Shares a store that the application created under the given name. The application initializes the store and
        /// disposes it after the actor system terminates; the plugins never dispose it.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="storeName">The store name: letters, digits, '-' and '_'.</param>
        /// <param name="store">The initialized store.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        /// <exception cref="ArgumentException">When a store with this name is already configured.</exception>
        /// <exception cref="ConfigurationException">When the store name is invalid.</exception>
        public static AkkaConfigurationBuilder WithRavenDbStore(this AkkaConfigurationBuilder builder, string storeName, IDocumentStore store)
        {
            if (builder is null)
                throw new ArgumentNullException(nameof(builder));

            CheckNotConfigured(builder, storeName);
            GetOrAddSetup(builder).AddStore(storeName, store);
            return builder;
        }

        // Checks the name and the stores configured so far; a name in both the configuration and the setup also fails when the stores are first used
        private static void CheckNotConfigured(AkkaConfigurationBuilder builder, string storeName)
        {
            var config = builder.Configuration.HasValue ? builder.Configuration.Value : Config.Empty;
            if (RavenDbStoreSettings.Get(config, storeName) is not null)
                throw new ArgumentException($"RavenDB store '{storeName}' is already configured", nameof(storeName));
        }

        private static RavenDbStoresSetup GetOrAddSetup(AkkaConfigurationBuilder builder)
        {
            var setup = builder.Setups.OfType<RavenDbStoresSetup>().FirstOrDefault();
            if (setup is null)
            {
                setup = new RavenDbStoresSetup();
                builder.AddSetup(setup);
            }

            return setup;
        }
    }
}

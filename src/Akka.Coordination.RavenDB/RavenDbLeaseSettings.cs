using Akka.Configuration;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Connection settings of the RavenDB lease, read from the <c>akka.coordination.lease.ravendb</c> section.
    /// The timing settings (heartbeat and operation timeouts) are part of <see cref="LeaseSettings.TimeoutSettings"/>.
    /// <para>
    /// The lease uses the shared store named by <see cref="StoreName"/>; otherwise its own connection (<see cref="Urls"/> and
    /// <see cref="Name"/>); otherwise the default shared store (<c>akka.ravendb.stores.default</c>).
    /// </para>
    /// </summary>
    public sealed class RavenDbLeaseSettings
    {
        /// <summary>
        /// Path of the lease section in the configuration.
        /// </summary>
        public const string ConfigPath = "akka.coordination.lease.ravendb";

        /// <summary>
        /// Name of the shared store (<c>akka.ravendb.stores.&lt;name&gt;</c>) that holds the leases, or <c>null</c> when it is not set.
        /// When set, <see cref="Urls"/>, <see cref="Name"/> and <see cref="CertificatePath"/> are not used.
        /// </summary>
        public string? StoreName { get; }

        /// <summary>
        /// URLs of the RavenDB cluster, or an empty array when the lease has no connection of its own.
        /// </summary>
        public string[] Urls { get; }

        /// <summary>
        /// Name of the database that stores the leases, or <c>null</c> when the lease has no connection of its own.
        /// </summary>
        public string? Name { get; }

        /// <summary>
        /// Path of the client certificate, or <c>null</c> when the database is not secured.
        /// </summary>
        public string? CertificatePath { get; }

        private RavenDbLeaseSettings(string? storeName, string[] urls, string? name, string? certificatePath)
        {
            StoreName = storeName;
            Urls = urls;
            Name = name;
            CertificatePath = certificatePath;
        }

        /// <summary>
        /// Reads the settings from the lease section of the configuration.
        /// </summary>
        /// <exception cref="ConfigurationException">When only one of <c>urls</c> and <c>name</c> is set, and <c>store-name</c> is not.</exception>
        public static RavenDbLeaseSettings Create(Config config)
        {
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<RavenDbLeaseSettings>();

            var storeName = config.GetString("store-name");
            var urls = config.GetStringList("urls")?.ToArray() ?? [];
            var name = config.GetString("name");
            var certificatePath = config.GetString("certificate-path");

            if (string.IsNullOrWhiteSpace(storeName) == false)
                return new RavenDbLeaseSettings(storeName, [], null, null);

            // Both or neither: with neither, the lease uses the default store
            var hasName = string.IsNullOrWhiteSpace(name) == false;
            if (urls.Length == 0 && hasName)
                throw new ConfigurationException("RavenDB lease setting 'urls' must contain at least one URL");

            if (urls.Length > 0 && hasName == false)
                throw new ConfigurationException("RavenDB lease setting 'name' must be provided");

            return new RavenDbLeaseSettings(null, urls, hasName ? name : null, string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath);
        }
    }
}

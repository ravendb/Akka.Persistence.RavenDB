using Akka.Configuration;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Connection settings of the RavenDB lease, read from the <c>akka.coordination.lease.ravendb</c> section.
    /// The timing settings (heartbeat and operation timeouts) are part of <see cref="LeaseSettings.TimeoutSettings"/>.
    /// </summary>
    public sealed class RavenDbLeaseSettings
    {
        /// <summary>
        /// Path of the lease section in the configuration.
        /// </summary>
        public const string ConfigPath = "akka.coordination.lease.ravendb";

        /// <summary>
        /// Name of the environment variable that holds the password of the client certificate.
        /// </summary>
        public const string CertificatePasswordVariable = "RAVEN_CERTIFICATE_PASSWORD";

        /// <summary>
        /// URLs of the RavenDB cluster.
        /// </summary>
        public string[] Urls { get; }

        /// <summary>
        /// Name of the database that stores the leases.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Path of the client certificate, or <c>null</c> when the database is not secured.
        /// </summary>
        public string? CertificatePath { get; }

        private RavenDbLeaseSettings(string[] urls, string name, string? certificatePath)
        {
            Urls = urls;
            Name = name;
            CertificatePath = certificatePath;
        }

        /// <summary>
        /// Reads the settings from the lease section of the configuration.
        /// </summary>
        /// <exception cref="ConfigurationException">When <c>urls</c> or <c>name</c> is missing.</exception>
        public static RavenDbLeaseSettings Create(Config config)
        {
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<RavenDbLeaseSettings>();

            var urls = config.GetStringList("urls")?.ToArray() ?? [];
            if (urls.Length == 0)
                throw new ConfigurationException("RavenDB lease setting 'urls' must contain at least one URL");

            var name = config.GetString("name");
            if (string.IsNullOrWhiteSpace(name))
                throw new ConfigurationException("RavenDB lease setting 'name' must be provided");

            var certificatePath = config.GetString("certificate-path");

            return new RavenDbLeaseSettings(urls, name, string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath);
        }
    }
}

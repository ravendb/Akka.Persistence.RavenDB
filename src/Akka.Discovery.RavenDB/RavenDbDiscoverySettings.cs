// Based on RedisDiscoverySettings from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using System.Net;
using Akka.Configuration;

namespace Akka.Discovery.RavenDb
{
    // Inside Akka.Discovery, "Config" means the Akka.Discovery.Config namespace (the "config" discovery method)
    using Config = Akka.Configuration.Config;

    /// <summary>
    /// Settings of the RavenDB service discovery, read from the <c>akka.discovery.ravendb</c> section
    /// (or from the section of another discovery method that uses this implementation).
    /// </summary>
    public sealed class RavenDbDiscoverySettings
    {
        /// <summary>
        /// Path of the default discovery section in the configuration.
        /// </summary>
        public const string ConfigPath = "akka.discovery.ravendb";

        /// <summary>
        /// Name of the environment variable that holds the password of the client certificate.
        /// </summary>
        public const string CertificatePasswordVariable = "RAVEN_CERTIFICATE_PASSWORD";

        /// <summary>
        /// The default values of all settings (the embedded <c>reference.conf</c>).
        /// </summary>
        public static Config DefaultConfiguration
            => ConfigurationFactory.FromResource<RavenDbDiscoverySettings>("Akka.Discovery.RavenDb.reference.conf");

        /// <summary>
        /// When true, this node only looks up other nodes and does not register itself.
        /// </summary>
        public bool ReadOnly { get; }

        /// <summary>
        /// The service name of the cluster.
        /// </summary>
        public string ServiceName { get; }

        /// <summary>
        /// The public host name or IP address of this node.
        /// </summary>
        public string HostName { get; }

        /// <summary>
        /// The public Akka.Management HTTP port of this node.
        /// </summary>
        public int Port { get; }

        /// <summary>
        /// URLs of the RavenDB cluster.
        /// </summary>
        public string[] Urls { get; }

        /// <summary>
        /// Name of the database that stores the discovery documents.
        /// </summary>
        public string DatabaseName { get; }

        /// <summary>
        /// Path of the client certificate, or <c>null</c> when the database is not secured.
        /// </summary>
        public string? CertificatePath { get; }

        /// <summary>
        /// How long the document of a node is kept after its last heartbeat.
        /// </summary>
        public TimeSpan Ttl { get; }

        /// <summary>
        /// How often a node refreshes its document.
        /// </summary>
        public TimeSpan TtlHeartbeatInterval { get; }

        /// <summary>
        /// The configured stale threshold; <see cref="TimeSpan.Zero"/> means the default (see <see cref="EffectiveStaleTtlThreshold"/>).
        /// </summary>
        public TimeSpan StaleTtlThreshold { get; }

        /// <summary>
        /// Timeout for a single RavenDB operation.
        /// </summary>
        public TimeSpan OperationTimeout { get; }

        /// <summary>
        /// The value by which the delay before each registration retry grows.
        /// </summary>
        public TimeSpan RetryBackoff { get; }

        /// <summary>
        /// The maximum delay between retries.
        /// </summary>
        public TimeSpan MaximumRetryBackoff { get; }

        /// <summary>
        /// Lookups skip documents whose last heartbeat is older than this: <see cref="StaleTtlThreshold"/> when set,
        /// otherwise min(3 x <see cref="TtlHeartbeatInterval"/>, <see cref="Ttl"/>).
        /// </summary>
        public TimeSpan EffectiveStaleTtlThreshold
        {
            get
            {
                if (StaleTtlThreshold != TimeSpan.Zero)
                    return StaleTtlThreshold;

                var threshold = new TimeSpan(TtlHeartbeatInterval.Ticks * 3);
                return threshold < Ttl ? threshold : Ttl;
            }
        }

        private RavenDbDiscoverySettings(
            bool readOnly,
            string serviceName,
            string hostName,
            int port,
            string[] urls,
            string databaseName,
            string? certificatePath,
            TimeSpan ttl,
            TimeSpan ttlHeartbeatInterval,
            TimeSpan staleTtlThreshold,
            TimeSpan operationTimeout,
            TimeSpan retryBackoff,
            TimeSpan maximumRetryBackoff)
        {
            ReadOnly = readOnly;
            ServiceName = serviceName;
            HostName = hostName;
            Port = port;
            Urls = urls;
            DatabaseName = databaseName;
            CertificatePath = certificatePath;
            Ttl = ttl;
            TtlHeartbeatInterval = ttlHeartbeatInterval;
            StaleTtlThreshold = staleTtlThreshold;
            OperationTimeout = operationTimeout;
            RetryBackoff = retryBackoff;
            MaximumRetryBackoff = maximumRetryBackoff;
        }

        /// <summary>
        /// Reads the settings from the <c>akka.discovery.ravendb</c> section of the actor system configuration.
        /// </summary>
        /// <exception cref="ConfigurationException">When a setting is missing or invalid.</exception>
        public static RavenDbDiscoverySettings Create(Config systemConfig)
            => Create(systemConfig, systemConfig.GetConfig(ConfigPath));

        /// <summary>
        /// Reads the settings from a discovery section; missing values come from the defaults.
        /// </summary>
        /// <param name="systemConfig">The actor system configuration, used for the remoting public host name fallback.</param>
        /// <param name="discoveryConfig">The discovery section (for example <c>akka.discovery.ravendb</c>).</param>
        /// <exception cref="ConfigurationException">When a setting is missing or invalid.</exception>
        public static RavenDbDiscoverySettings Create(Config systemConfig, Config? discoveryConfig)
        {
            var config = (discoveryConfig ?? Config.Empty).WithFallback(DefaultConfiguration.GetConfig(ConfigPath));

            // The host falls back to the remoting public host name, then to the machine name
            var hostName = config.GetString("public-hostname");
            if (string.IsNullOrWhiteSpace(hostName))
                hostName = systemConfig?.GetString("akka.remote.dot-netty.tcp.public-hostname");
            if (string.IsNullOrWhiteSpace(hostName))
                hostName = Dns.GetHostName();

            var serviceName = config.GetString("service-name");
            if (string.IsNullOrWhiteSpace(serviceName))
                throw Invalid("service-name", "must be provided");

            var port = config.GetInt("public-port");
            if (port < 1 || port > 65535)
                throw Invalid("public-port", "must be from 1 to 65535");

            var urls = config.GetStringList("urls")?.ToArray() ?? [];
            if (urls.Length == 0)
                throw Invalid("urls", "must contain at least one URL");

            var databaseName = config.GetString("name");
            if (string.IsNullOrWhiteSpace(databaseName))
                throw Invalid("name", "must be provided");

            var certificatePath = config.GetString("certificate-path");

            var ttl = config.GetTimeSpan("ttl");
            if (ttl <= TimeSpan.Zero)
                throw Invalid("ttl", "must be greater than zero");

            var heartbeatInterval = config.GetTimeSpan("ttl-heartbeat-interval");
            if (heartbeatInterval <= TimeSpan.Zero || heartbeatInterval >= ttl)
                throw Invalid("ttl-heartbeat-interval", "must be greater than zero and less than ttl");

            var staleThreshold = config.GetTimeSpan("stale-ttl-threshold");
            if (staleThreshold != TimeSpan.Zero && staleThreshold <= heartbeatInterval)
                throw Invalid("stale-ttl-threshold", "must be 0 or greater than ttl-heartbeat-interval");

            var operationTimeout = config.GetTimeSpan("operation-timeout");
            if (operationTimeout <= TimeSpan.Zero)
                throw Invalid("operation-timeout", "must be greater than zero");

            var retryBackoff = config.GetTimeSpan("retry-backoff");
            if (retryBackoff <= TimeSpan.Zero)
                throw Invalid("retry-backoff", "must be greater than zero");

            var maximumRetryBackoff = config.GetTimeSpan("max-retry-backoff");
            if (maximumRetryBackoff < retryBackoff)
                throw Invalid("max-retry-backoff", "must not be less than retry-backoff");

            return new RavenDbDiscoverySettings(
                config.GetBoolean("read-only"),
                serviceName,
                hostName!,
                port,
                urls,
                databaseName,
                string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath,
                ttl,
                heartbeatInterval,
                staleThreshold,
                operationTimeout,
                retryBackoff,
                maximumRetryBackoff);
        }

        private static ConfigurationException Invalid(string key, string reason)
            => new($"RavenDB discovery setting '{key}' {reason}");

        /// <inheritdoc/>
        public override string ToString()
            => $"RavenDbDiscoverySettings(ReadOnly: {ReadOnly}, ServiceName: {ServiceName}, HostName: {HostName}, Port: {Port}, " +
               $"Urls: [{string.Join(", ", Urls)}], DatabaseName: {DatabaseName}, Ttl: {Ttl}, TtlHeartbeatInterval: {TtlHeartbeatInterval}, " +
               $"EffectiveStaleTtlThreshold: {EffectiveStaleTtlThreshold}, OperationTimeout: {OperationTimeout}, " +
               $"RetryBackoff: {RetryBackoff}, MaximumRetryBackoff: {MaximumRetryBackoff})";
    }
}

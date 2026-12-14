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
        /// Name of the shared store (<c>akka.ravendb.stores.&lt;name&gt;</c>) that holds the discovery documents, or <c>null</c>
        /// when it is not set. When set, <see cref="Urls"/>, <see cref="DatabaseName"/> and <see cref="CertificatePath"/> are not used.
        /// When neither this nor <see cref="Urls"/> and <see cref="DatabaseName"/> are set, the discovery uses the default shared store.
        /// </summary>
        public string? StoreName { get; }

        /// <summary>
        /// URLs of the RavenDB cluster, or an empty array when the discovery has no connection of its own.
        /// </summary>
        public string[] Urls { get; }

        /// <summary>
        /// Name of the database that stores the discovery documents, or <c>null</c> when the discovery has no connection of its own.
        /// </summary>
        public string? DatabaseName { get; }

        /// <summary>
        /// Path of the client certificate, or <c>null</c> when the database is not secured.
        /// </summary>
        public string? CertificatePath { get; }

        /// <summary>
        /// How long a node is found after its last successful heartbeat (its document's <c>@expires</c> = write time + ttl).
        /// </summary>
        public TimeSpan Ttl { get; }

        /// <summary>
        /// How often a node writes its document. At most half of <see cref="Ttl"/>.
        /// </summary>
        public TimeSpan TtlHeartbeatInterval { get; }

        /// <summary>
        /// Timeout for a single RavenDB write.
        /// </summary>
        public TimeSpan OperationTimeout { get; }

        private RavenDbDiscoverySettings(
            bool readOnly,
            string serviceName,
            string hostName,
            int port,
            string? storeName,
            string[] urls,
            string? databaseName,
            string? certificatePath,
            TimeSpan ttl,
            TimeSpan ttlHeartbeatInterval,
            TimeSpan operationTimeout)
        {
            ReadOnly = readOnly;
            ServiceName = serviceName;
            HostName = hostName;
            Port = port;
            StoreName = storeName;
            Urls = urls;
            DatabaseName = databaseName;
            CertificatePath = certificatePath;
            Ttl = ttl;
            TtlHeartbeatInterval = ttlHeartbeatInterval;
            OperationTimeout = operationTimeout;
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

            // A store name wins over the own connection; otherwise urls and name are set together, or neither for the default store
            string? storeName = config.GetString("store-name");
            string[] urls = [];
            string? databaseName = null;
            string? certificatePath = null;
            if (string.IsNullOrWhiteSpace(storeName))
            {
                storeName = null;
                urls = config.GetStringList("urls")?.ToArray() ?? [];
                databaseName = config.GetString("name");
                var hasName = string.IsNullOrWhiteSpace(databaseName) == false;
                if (urls.Length == 0 && hasName)
                    throw Invalid("urls", "must contain at least one URL");

                if (urls.Length > 0 && hasName == false)
                    throw Invalid("name", "must be provided");

                databaseName = hasName ? databaseName : null;
                certificatePath = config.GetString("certificate-path");
            }

            var ttl = config.GetTimeSpan("ttl");
            if (ttl <= TimeSpan.Zero)
                throw Invalid("ttl", "must be greater than zero");

            var heartbeatInterval = config.GetTimeSpan("ttl-heartbeat-interval");
            if (heartbeatInterval <= TimeSpan.Zero || heartbeatInterval.Ticks > ttl.Ticks / 2)
                throw Invalid("ttl-heartbeat-interval", "must be greater than zero and at most half of ttl");

            var operationTimeout = config.GetTimeSpan("operation-timeout");
            if (operationTimeout <= TimeSpan.Zero)
                throw Invalid("operation-timeout", "must be greater than zero");

            return new RavenDbDiscoverySettings(
                config.GetBoolean("read-only"),
                serviceName,
                hostName!,
                port,
                storeName,
                urls,
                databaseName,
                string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath,
                ttl,
                heartbeatInterval,
                operationTimeout);
        }

        private static ConfigurationException Invalid(string key, string reason)
            => new($"RavenDB discovery setting '{key}' {reason}");

        /// <inheritdoc/>
        public override string ToString()
            => $"RavenDbDiscoverySettings(ReadOnly: {ReadOnly}, ServiceName: {ServiceName}, HostName: {HostName}, Port: {Port}, " +
               $"StoreName: {StoreName ?? "none"}, Urls: [{string.Join(", ", Urls)}], DatabaseName: {DatabaseName ?? "none"}, Ttl: {Ttl}, TtlHeartbeatInterval: {TtlHeartbeatInterval}, " +
               $"OperationTimeout: {OperationTimeout})";
    }
}

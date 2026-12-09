// Based on RedisDiscoveryOptions from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using System.Text;
using Akka.Actor.Setup;
using Akka.Hosting;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Akka.Hosting options of the RavenDB service discovery. Pass it to
    /// <see cref="RavenDbDiscoveryHostingExtensions.WithRavenDbDiscovery(AkkaConfigurationBuilder, RavenDbDiscoveryOptions)"/>.
    /// Unset values keep the defaults of the <c>akka.discovery.ravendb</c> section.
    /// </summary>
    public sealed class RavenDbDiscoveryOptions : IDiscoveryOptions
    {
        /// <summary>
        /// Name of the discovery method, and of its section under <c>akka.discovery</c>. Defaults to <c>ravendb</c>.
        /// </summary>
        public string ConfigPath { get; set; } = "ravendb";

        /// <summary>
        /// The service discovery implementation.
        /// </summary>
        public Type Class => typeof(RavenDbServiceDiscovery);

        /// <summary>
        /// When true (the default), sets <c>akka.discovery.method</c> to <see cref="ConfigPath"/>, so that
        /// Cluster Bootstrap uses this discovery method.
        /// </summary>
        public bool IsDefaultPlugin { get; set; } = true;

        /// <summary>
        /// When true, this node only looks up other nodes and does not register itself
        /// (for example, a ClusterClient application outside the cluster).
        /// </summary>
        public bool? ReadOnly { get; set; }

        /// <summary>
        /// The public host name or IP address of this node.
        /// </summary>
        public string? HostName { get; set; }

        /// <summary>
        /// The public Akka.Management HTTP port of this node. It must match the Akka.Management HTTP port.
        /// </summary>
        public int? Port { get; set; }

        /// <summary>
        /// The service name of the cluster. Cluster Bootstrap must look up the same name.
        /// </summary>
        public string? ServiceName { get; set; }

        /// <summary>
        /// Name of the shared store (<c>akka.ravendb.stores.&lt;name&gt;</c>, for example added with <c>WithRavenDbStore</c>) that holds
        /// the discovery documents. When set, <see cref="Urls"/>, <see cref="Name"/> and <see cref="CertificatePath"/> are not used.
        /// When neither this nor <see cref="Urls"/> and <see cref="Name"/> are set, the discovery uses the default shared store.
        /// </summary>
        public string? StoreName { get; set; }

        /// <summary>
        /// URLs of the RavenDB cluster.
        /// </summary>
        public string[]? Urls { get; set; }

        /// <summary>
        /// Name of the database that stores the discovery documents. The database must exist.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Path of the client certificate of a secured database. Its password is read from the
        /// <c>RAVEN_CERTIFICATE_PASSWORD</c> environment variable.
        /// </summary>
        public string? CertificatePath { get; set; }

        /// <summary>
        /// How long the document of a node is kept after its last heartbeat.
        /// </summary>
        public TimeSpan? Ttl { get; set; }

        /// <summary>
        /// How often a node refreshes its document. Must be less than <see cref="Ttl"/>.
        /// </summary>
        public TimeSpan? TtlHeartbeatInterval { get; set; }

        /// <summary>
        /// Lookups skip documents whose last heartbeat is older than this. If zero,
        /// min(3 x <see cref="TtlHeartbeatInterval"/>, <see cref="Ttl"/>) is used.
        /// </summary>
        public TimeSpan? StaleTtlThreshold { get; set; }

        /// <summary>
        /// Timeout for a single RavenDB operation.
        /// </summary>
        public TimeSpan? OperationTimeout { get; set; }

        /// <summary>
        /// The value by which the delay before each registration retry grows.
        /// </summary>
        public TimeSpan? RetryBackoff { get; set; }

        /// <summary>
        /// The maximum delay between registration retries.
        /// </summary>
        public TimeSpan? MaximumRetryBackoff { get; set; }

        /// <inheritdoc/>
        public void Apply(AkkaConfigurationBuilder builder, Setup? setup = null)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"akka.discovery.{ConfigPath} {{");
            sb.AppendLine($"class = {Class.AssemblyQualifiedName!.ToHocon()}");

            if (ReadOnly is not null)
                sb.AppendLine($"read-only = {ReadOnly.ToHocon()}");

            if (HostName is not null)
                sb.AppendLine($"public-hostname = {HostName.ToHocon()}");

            if (Port is not null)
                sb.AppendLine($"public-port = {Port}");

            if (ServiceName is not null)
                sb.AppendLine($"service-name = {ServiceName.ToHocon()}");

            if (StoreName is not null)
                sb.AppendLine($"store-name = {StoreName.ToHocon()}");

            if (Urls is { Length: > 0 })
                sb.AppendLine($"urls = [{string.Join(",", Urls.Select(url => url.ToHocon()))}]");

            if (Name is not null)
                sb.AppendLine($"name = {Name.ToHocon()}");

            if (CertificatePath is not null)
                sb.AppendLine($"certificate-path = {CertificatePath.ToHocon()}");

            if (Ttl is not null)
                sb.AppendLine($"ttl = {Ttl.ToHocon()}");

            if (TtlHeartbeatInterval is not null)
                sb.AppendLine($"ttl-heartbeat-interval = {TtlHeartbeatInterval.ToHocon()}");

            if (StaleTtlThreshold is not null)
                sb.AppendLine($"stale-ttl-threshold = {StaleTtlThreshold.ToHocon()}");

            if (OperationTimeout is not null)
                sb.AppendLine($"operation-timeout = {OperationTimeout.ToHocon()}");

            if (RetryBackoff is not null)
                sb.AppendLine($"retry-backoff = {RetryBackoff.ToHocon()}");

            if (MaximumRetryBackoff is not null)
                sb.AppendLine($"max-retry-backoff = {MaximumRetryBackoff.ToHocon()}");

            sb.AppendLine("}");

            if (IsDefaultPlugin)
                builder.AddHocon($"akka.discovery.method = {ConfigPath.ToHocon()}", HoconAddMode.Prepend);

            builder.AddHocon(sb.ToString(), HoconAddMode.Prepend);
        }
    }
}

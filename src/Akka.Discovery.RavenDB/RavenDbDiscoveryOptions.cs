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
    /// The discovery uses the shared RavenDB document store (<c>akka.ravendb</c>).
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
        /// How long a node is found after its last successful heartbeat.
        /// </summary>
        public TimeSpan? Ttl { get; set; }

        /// <summary>
        /// How often a node writes its document. At most half of <see cref="Ttl"/>.
        /// </summary>
        public TimeSpan? TtlHeartbeatInterval { get; set; }

        /// <summary>
        /// Timeout for a single heartbeat: writing the node's document and deleting the expired ones.
        /// </summary>
        public TimeSpan? OperationTimeout { get; set; }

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

            if (Ttl is not null)
                sb.AppendLine($"ttl = {Ttl.ToHocon()}");

            if (TtlHeartbeatInterval is not null)
                sb.AppendLine($"ttl-heartbeat-interval = {TtlHeartbeatInterval.ToHocon()}");

            if (OperationTimeout is not null)
                sb.AppendLine($"operation-timeout = {OperationTimeout.ToHocon()}");

            sb.AppendLine("}");

            if (IsDefaultPlugin)
                builder.AddHocon($"akka.discovery.method = {ConfigPath.ToHocon()}", HoconAddMode.Prepend);

            builder.AddHocon(sb.ToString(), HoconAddMode.Prepend);
        }
    }
}

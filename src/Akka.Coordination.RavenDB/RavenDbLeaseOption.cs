using System.Text;
using Akka.Actor.Setup;
using Akka.Hosting;
using Akka.Hosting.Coordination;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Akka.Hosting options of the RavenDB lease. Pass it to <see cref="RavenDbLeaseHostingExtensions.WithRavenDbLease(AkkaConfigurationBuilder, RavenDbLeaseOption)"/>,
    /// and as the lease implementation of the features that use a lease (for example Cluster Singleton or Sharding).
    /// Unset values keep the defaults of the <c>akka.coordination.lease.ravendb</c> section.
    /// </summary>
    public sealed class RavenDbLeaseOption : LeaseOptionBase
    {
        /// <summary>
        /// Name of the shared store (<c>akka.ravendb.stores.&lt;name&gt;</c>, for example added with <c>WithRavenDbStore</c>) that holds the leases.
        /// When set, <see cref="Urls"/>, <see cref="Name"/> and <see cref="CertificatePath"/> are not used. When neither this nor
        /// <see cref="Urls"/> and <see cref="Name"/> are set, the lease uses the default shared store.
        /// </summary>
        public string? StoreName { get; set; }

        /// <summary>
        /// URLs of the RavenDB cluster.
        /// </summary>
        public string[]? Urls { get; set; }

        /// <summary>
        /// Name of the database that stores the leases. The database must exist.
        /// </summary>
        public string? Name { get; set; }

        /// <summary>
        /// Path of the client certificate of a secured database. Its password is read from the
        /// <c>RAVEN_CERTIFICATE_PASSWORD</c> environment variable.
        /// </summary>
        public string? CertificatePath { get; set; }

        /// <summary>
        /// Each write sets the lease to expire this long after it. When the owner stops without releasing the lease,
        /// another owner can take it once RavenDB deletes the expired value.
        /// </summary>
        public TimeSpan? HeartbeatTimeout { get; set; }

        /// <summary>
        /// How often the owner refreshes the lease. Must be less than a third of <see cref="HeartbeatTimeout"/>.
        /// Defaults to max(5s, <see cref="HeartbeatTimeout"/> / 10).
        /// </summary>
        public TimeSpan? HeartbeatInterval { get; set; }

        /// <summary>
        /// Timeout for a single lease operation (acquire, heartbeat or release).
        /// </summary>
        public TimeSpan? LeaseOperationTimeout { get; set; }

        public override string ConfigPath => RavenDbLeaseSettings.ConfigPath;

        public override Type Class => typeof(RavenDbLease);

        public override void Apply(AkkaConfigurationBuilder builder, Setup? setup = null)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"{ConfigPath} {{");
            sb.AppendLine($"lease-class = {Class.AssemblyQualifiedName!.ToHocon()}");

            if (StoreName is not null)
                sb.AppendLine($"store-name = {StoreName.ToHocon()}");

            if (Urls is { Length: > 0 })
                sb.AppendLine($"urls = [{string.Join(",", Urls.Select(url => url.ToHocon()))}]");

            if (Name is not null)
                sb.AppendLine($"name = {Name.ToHocon()}");

            if (CertificatePath is not null)
                sb.AppendLine($"certificate-path = {CertificatePath.ToHocon()}");

            if (HeartbeatTimeout is not null)
                sb.AppendLine($"heartbeat-timeout = {HeartbeatTimeout.ToHocon()}");

            if (HeartbeatInterval is not null)
                sb.AppendLine($"heartbeat-interval = {HeartbeatInterval.ToHocon()}");

            if (LeaseOperationTimeout is not null)
                sb.AppendLine($"lease-operation-timeout = {LeaseOperationTimeout.ToHocon()}");

            sb.AppendLine("}");

            builder.AddHocon(sb.ToString(), HoconAddMode.Prepend);
        }
    }
}

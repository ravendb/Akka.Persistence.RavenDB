using System.Linq.Expressions;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Akka.Hosting;
using Raven.Client.Documents.Conventions;

namespace Akka.Persistence.RavenDb.Hosting;

public interface IRavenDbOptions
{
    /// <summary>
    /// Name of the database
    /// </summary>
    public string? Name { get; set; }
    /// <summary>
    /// Urls of the RavenDB server
    /// </summary>
    public string[] Urls { get; set; }
    /// <summary>
    /// Path to the certificate
    /// </summary>
    public string? CertificatePath { get; set; }
    /// <summary>
    /// Instance of the certificate
    /// </summary>
    public X509Certificate2? Certificate { get; set; }
    /// <summary>
    /// Http version to use for communication between the RavenDB client and server
    /// </summary>
    public Version? HttpVersion { get; set; }

    /// <summary>
    /// Flag to disable tcp compression
    /// </summary>
    public bool? DisableTcpCompression { get; set; }

    /// <summary>
    /// Timeout for save changes operation
    /// </summary>
    public TimeSpan? SaveChangesTimeout { get; set; }

    /// <summary>
    /// Timeout for the health check request. The plugin reports Unhealthy if the database does not respond within this time.
    /// The first check on a new connection may take longer: the client first retrieves the cluster topology with its own timeout.
    /// </summary>
    public TimeSpan? HealthCheckTimeout { get; set; }

    /// <summary>
    /// Name of a shared store (<c>akka.ravendb.stores.&lt;name&gt;</c>, for example added with <c>WithRavenDbStore</c>) to use
    /// instead of the plugin's own connection. When set, the connection and conventions options are not used; the shared store
    /// must use <c>LoadBalanceBehavior.UseSessionContext</c>, keep optimistic concurrency disabled and keep the default collection
    /// names, and the plugin never disposes it.
    /// </summary>
    public string? StoreName { get; set; }

    /// <summary>
    /// Allow to configure Conventions for the RavenDB client.
    /// Conventions set here take precedence over other options in this class.
    /// </summary>
    internal Action<DocumentConventions>? ModifyDocumentConventions { get; set; }

    internal void Apply(AkkaConfigurationBuilder builder);
}

internal static class RavenDbOptions
{
    public static void Build(StringBuilder sb, IRavenDbOptions options)
    {
        if (options.Name is not null)
            sb.AppendLine($"name = {options.Name.ToHocon()}");

        if(options.Urls is not null && options.Urls.Length > 0)
            sb.AppendLine($"urls = [{string.Join(",", options.Urls.Select(x => x.ToHocon()))}]");

        if (options.CertificatePath is not null)
            sb.AppendLine($"certificate-path = {options.CertificatePath.ToHocon()}");

        if (options.HttpVersion is not null)
            sb.AppendLine($"http-version = {options.HttpVersion.ToString().ToHocon()}");

        if (options.DisableTcpCompression is not null)
            sb.AppendLine($"disable-tcp-compression = {options.DisableTcpCompression.ToHocon()}");

        if (options.SaveChangesTimeout is not null)
            sb.AppendLine($"save-changes-timeout = {options.SaveChangesTimeout.ToHocon(allowInfinite: true, zeroIsInfinite: true)}");

        if (options.HealthCheckTimeout is not null)
            sb.AppendLine($"health-check-timeout = {options.HealthCheckTimeout.ToHocon(allowInfinite: true, zeroIsInfinite: true)}");

        if (options.StoreName is not null)
            sb.AppendLine($"store-name = {options.StoreName.ToHocon()}");
    }
}
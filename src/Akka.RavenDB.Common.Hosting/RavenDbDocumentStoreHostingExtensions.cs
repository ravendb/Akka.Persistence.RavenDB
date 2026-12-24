using System.Text;
using Akka.Hosting;
using Raven.Client.Documents;

namespace Akka.RavenDb.Common.Hosting
{
    /// <summary>
    /// Akka.Hosting extensions of the shared RavenDB document store (<see cref="RavenDbDocumentStore"/>).
    /// </summary>
    public static class RavenDbDocumentStoreHostingExtensions
    {
        /// <summary>
        /// Enables document expiration when the application starts, unless it is already enabled, on the database of a shared store
        /// that is configured in HOCON (<c>akka.ravendb</c>). The start fails when no shared store is configured.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbStore(this AkkaConfigurationBuilder builder)
            => builder.AddStartup((system, _) => RavenDbDocumentStore.Get(system).EnableExpirationAsync());

        /// <summary>
        /// Configures the shared store, which is created on first use and disposed when the actor system terminates.
        /// Document expiration is enabled on its default database when the application starts, unless it is already enabled.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="urls">URLs of the RavenDB cluster.</param>
        /// <param name="databaseName">Name of the database.</param>
        /// <param name="certificatePath">Path of the client certificate, or <c>null</c> when the database is not secured.
        /// The password is read from the <c>RAVEN_CERTIFICATE_PASSWORD</c> environment variable.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbStore(this AkkaConfigurationBuilder builder, string[] urls, string databaseName, string? certificatePath = null)
        {
            if (urls is null)
                throw new ArgumentNullException(nameof(urls));

            if (databaseName is null)
                throw new ArgumentNullException(nameof(databaseName));

            var hocon = new StringBuilder()
                .AppendLine($"{RavenDbDocumentStore.ConfigPath} {{")
                .AppendLine($"urls = [{string.Join(",", urls.Select(url => url.ToHocon()))}]")
                .AppendLine($"name = {databaseName.ToHocon()}");
            if (string.IsNullOrWhiteSpace(certificatePath) == false)
                hocon.AppendLine($"certificate-path = {certificatePath.ToHocon()}");
            hocon.AppendLine("}");

            return builder.AddHocon(hocon.ToString(), HoconAddMode.Prepend).WithRavenDbStore();
        }

        /// <summary>
        /// Configures the shared store with the connection of a store that the application created (see <see cref="RavenDbDocumentStoreSetup"/>).
        /// The application's other conventions and event handlers do not apply to the shared store.
        /// The application disposes its store after the actor system terminates: the shared store uses the same certificate object.
        /// Document expiration is enabled on its default database when the application starts, unless it is already enabled.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="store">The application's store.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbStore(this AkkaConfigurationBuilder builder, IDocumentStore store)
            => builder.AddSetup(new RavenDbDocumentStoreSetup(store)).WithRavenDbStore();
    }
}

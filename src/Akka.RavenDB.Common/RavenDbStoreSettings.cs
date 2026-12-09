using Akka.Configuration;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// The connection of a shared RavenDB document store: URLs, database and client certificate.
    /// Shared stores are configured by name in the <c>akka.ravendb.stores</c> section, for example
    /// <c>akka.ravendb.stores.default { urls = ["http://localhost:8080"], name = "Akka" }</c>.
    /// </summary>
    public sealed class RavenDbStoreSettings
    {
        /// <summary>
        /// Path of the section that holds the shared stores, one sub-section per store name.
        /// </summary>
        public const string ConfigPath = "akka.ravendb.stores";

        /// <summary>
        /// Name of the store used by a feature that configures neither a store name nor its own connection.
        /// </summary>
        public const string DefaultStoreName = "default";

        /// <summary>
        /// Name of the environment variable that holds the password of the client certificate.
        /// </summary>
        public const string CertificatePasswordVariable = "RAVEN_CERTIFICATE_PASSWORD";

        /// <summary>
        /// URLs of the RavenDB cluster.
        /// </summary>
        public string[] Urls { get; }

        /// <summary>
        /// Name of the database.
        /// </summary>
        public string DatabaseName { get; }

        /// <summary>
        /// Path of the client certificate, or <c>null</c> when the database is not secured.
        /// </summary>
        public string? CertificatePath { get; }

        /// <summary>
        /// Creates the connection of a store, for a feature that configures its own connection instead of a store name.
        /// </summary>
        /// <param name="urls">URLs of the RavenDB cluster; at least one.</param>
        /// <param name="databaseName">Name of the database.</param>
        /// <param name="certificatePath">Path of the client certificate, or <c>null</c> when the database is not secured.</param>
        /// <exception cref="ArgumentException">When <paramref name="urls"/> is empty or <paramref name="databaseName"/> is blank.</exception>
        public RavenDbStoreSettings(string[] urls, string databaseName, string? certificatePath = null)
        {
            if (urls is null || urls.Length == 0)
                throw new ArgumentException("At least one URL must be provided", nameof(urls));

            if (string.IsNullOrWhiteSpace(databaseName))
                throw new ArgumentException("The database name must be provided", nameof(databaseName));

            Urls = urls;
            DatabaseName = databaseName;
            CertificatePath = string.IsNullOrWhiteSpace(certificatePath) ? null : certificatePath;
        }

        /// <summary>
        /// Reads the store with the given name from <c>akka.ravendb.stores</c>.
        /// </summary>
        /// <param name="config">The actor system configuration.</param>
        /// <param name="storeName">The store name: letters, digits, '-' and '_'.</param>
        /// <returns>The store's settings, or <c>null</c> when no store has this name.</returns>
        /// <exception cref="ConfigurationException">When the store name is invalid, or the store lacks <c>urls</c> or <c>name</c>.</exception>
        public static RavenDbStoreSettings? Get(Config config, string storeName)
        {
            if (config is null)
                throw new ArgumentNullException(nameof(config));

            if (IsValidStoreName(storeName) == false)
                throw new ConfigurationException(InvalidStoreNameMessage(storeName));

            var path = $"{ConfigPath}.{storeName}";
            if (config.HasPath(path) == false)
                return null;

            var store = config.GetConfig(path);

            var urls = store.GetStringList("urls")?.ToArray() ?? [];
            if (urls.Length == 0)
                throw Invalid(storeName, "urls", "must contain at least one URL");

            var databaseName = store.GetString("name");
            if (string.IsNullOrWhiteSpace(databaseName))
                throw Invalid(storeName, "name", "must be provided");

            return new RavenDbStoreSettings(urls, databaseName, store.GetString("certificate-path"));
        }

        // Other characters would change the configuration path ('.' nests a section) or need quoting
        internal static bool IsValidStoreName(string? storeName)
        {
            if (string.IsNullOrEmpty(storeName))
                return false;

            foreach (var c in storeName!)
            {
                if (c is not ((>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_'))
                    return false;
            }

            return true;
        }

        internal static string InvalidStoreNameMessage(string? storeName)
            => $"RavenDB store name '{storeName}' is invalid: use only letters, digits, '-' and '_'";

        private static ConfigurationException Invalid(string storeName, string key, string reason)
            => new($"RavenDB store '{storeName}' setting '{key}' {reason}");

        /// <inheritdoc/>
        public override string ToString()
            => $"RavenDbStoreSettings(Urls: [{string.Join(", ", Urls)}], DatabaseName: {DatabaseName}, CertificatePath: {CertificatePath ?? "none"})";
    }
}

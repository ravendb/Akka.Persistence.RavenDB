// Based on AkkaHostingExtensions from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using Akka.Hosting;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Akka.Hosting extensions of the RavenDB service discovery.
    /// </summary>
    public static class RavenDbDiscoveryHostingExtensions
    {
        /// <summary>
        /// Adds the RavenDB service discovery to the actor system. This only configures the discovery method:
        /// Cluster Bootstrap must be configured too, and it registers this node when it starts.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="urls">URLs of the RavenDB cluster.</param>
        /// <param name="databaseName">Name of the database that stores the discovery documents. The database must exist.</param>
        /// <param name="serviceName">The service name of the cluster; <c>null</c> keeps the default.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbDiscovery(
            this AkkaConfigurationBuilder builder,
            string[] urls,
            string databaseName,
            string? serviceName = null)
            => builder.WithRavenDbDiscovery(new RavenDbDiscoveryOptions
            {
                Urls = urls,
                Name = databaseName,
                ServiceName = serviceName
            });

        /// <summary>
        /// Adds the RavenDB service discovery to the actor system. This only configures the discovery method:
        /// Cluster Bootstrap must be configured too, and it registers this node when it starts.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="configure">Sets the options of the discovery.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbDiscovery(
            this AkkaConfigurationBuilder builder,
            Action<RavenDbDiscoveryOptions> configure)
        {
            if (configure is null)
                throw new ArgumentNullException(nameof(configure));

            var options = new RavenDbDiscoveryOptions();
            configure(options);
            return builder.WithRavenDbDiscovery(options);
        }

        /// <summary>
        /// Adds the RavenDB service discovery to the actor system. This only configures the discovery method:
        /// Cluster Bootstrap must be configured too, and it registers this node when it starts.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="options">The options of the discovery.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbDiscovery(
            this AkkaConfigurationBuilder builder,
            RavenDbDiscoveryOptions options)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));

            // Apply writes the "class" setting; the other unset values come from the defaults when the settings are read
            options.Apply(builder);
            return builder;
        }
    }
}

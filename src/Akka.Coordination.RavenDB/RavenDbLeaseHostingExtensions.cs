using Akka.Hosting;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// Akka.Hosting extensions of the RavenDB lease.
    /// </summary>
    public static class RavenDbLeaseHostingExtensions
    {
        /// <summary>
        /// Adds the RavenDB <see cref="Lease"/> to the actor system. This only configures the lease: the features that use it
        /// (for example Cluster Singleton or Sharding) must be configured to use it too.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="urls">URLs of the RavenDB cluster.</param>
        /// <param name="databaseName">Name of the database that stores the leases. The database must exist.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbLease(this AkkaConfigurationBuilder builder, string[] urls, string databaseName)
            => builder.WithRavenDbLease(new RavenDbLeaseOption { Urls = urls, Name = databaseName });

        /// <summary>
        /// Adds the RavenDB <see cref="Lease"/> to the actor system. This only configures the lease: the features that use it
        /// (for example Cluster Singleton or Sharding) must be configured to use it too.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="configure">Sets the options of the lease.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbLease(this AkkaConfigurationBuilder builder, Action<RavenDbLeaseOption> configure)
        {
            if (configure is null)
                throw new ArgumentNullException(nameof(configure));

            var options = new RavenDbLeaseOption();
            configure(options);
            return builder.WithRavenDbLease(options);
        }

        /// <summary>
        /// Adds the RavenDB <see cref="Lease"/> to the actor system. This only configures the lease: the features that use it
        /// (for example Cluster Singleton or Sharding) must be configured to use it too.
        /// </summary>
        /// <param name="builder">The builder instance being configured.</param>
        /// <param name="options">The options of the lease.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public static AkkaConfigurationBuilder WithRavenDbLease(this AkkaConfigurationBuilder builder, RavenDbLeaseOption options)
        {
            if (options is null)
                throw new ArgumentNullException(nameof(options));

            options.Apply(builder);
            builder.AddHocon(RavenDbLease.DefaultConfiguration, HoconAddMode.Append);
            return builder;
        }
    }
}

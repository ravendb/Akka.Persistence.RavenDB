using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence.RavenDb.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Akka.Coordination.RavenDb.Tests
{
    public class RavenDbLeaseHostingSpec : RavenDbTestBase
    {
        private static Config LeaseConfig(Action<AkkaConfigurationBuilder> configure)
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
            configure(builder);
            Assert.True(builder.Configuration.HasValue);
            return builder.Configuration.Value.GetConfig(RavenDbLease.ConfigPath);
        }

        [Fact]
        public void Options_should_be_written_to_the_lease_section()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(new RavenDbLeaseOption
            {
                HeartbeatTimeout = TimeSpan.FromSeconds(60),
                HeartbeatInterval = TimeSpan.FromSeconds(6),
                LeaseOperationTimeout = TimeSpan.FromSeconds(10)
            }));

            Assert.Equal(typeof(RavenDbLease), Type.GetType(config.GetString("lease-class")));
            Assert.Equal(TimeSpan.FromSeconds(60), config.GetTimeSpan("heartbeat-timeout"));
            Assert.Equal(TimeSpan.FromSeconds(6), config.GetTimeSpan("heartbeat-interval"));
            Assert.Equal(TimeSpan.FromSeconds(10), config.GetTimeSpan("lease-operation-timeout"));
        }

        [Fact]
        public void Unset_options_should_keep_the_defaults()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(new RavenDbLeaseOption()));

            Assert.Equal(TimeSpan.FromSeconds(120), config.GetTimeSpan("heartbeat-timeout"));
            Assert.Equal(TimeSpan.FromSeconds(15), config.GetTimeSpan("lease-operation-timeout"));

            // The timing settings Akka builds from the section: the interval defaults to max(5s, timeout / 10)
            var timeouts = TimeoutSettings.Create(config);
            Assert.Equal(TimeSpan.FromSeconds(12), timeouts.HeartbeatInterval);
        }

        [Fact]
        public void Configure_action_should_set_the_options()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(options => options.HeartbeatTimeout = TimeSpan.FromSeconds(60)));

            Assert.Equal(TimeSpan.FromSeconds(60), config.GetTimeSpan("heartbeat-timeout"));
            Assert.Equal(typeof(RavenDbLease), Type.GetType(config.GetString("lease-class")));
        }

        [Fact]
        public async Task Lease_should_be_acquired_with_the_connection_of_the_persistence_plugin()
        {
            using var store = NewDatabase();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-lease-spec", builder => builder
                    .WithRavenDbPersistence(store.Urls, store.Database)
                    .WithRavenDbLease(new RavenDbLeaseOption())))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                var lease = LeaseProvider.Get(system).GetLease("test-lease", RavenDbLease.ConfigPath, "owner-1");

                Assert.True(await lease.Acquire());
                Assert.True(lease.CheckLease());
            }
            finally
            {
                await host.StopAsync();
            }
        }
    }
}

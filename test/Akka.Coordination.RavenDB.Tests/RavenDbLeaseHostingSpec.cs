using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.RavenDb.Common;
using Akka.RavenDb.Common.Hosting;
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
            return builder.Configuration.Value.GetConfig(RavenDbLeaseSettings.ConfigPath);
        }

        [Fact]
        public void Options_should_be_written_to_the_lease_section()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(new RavenDbLeaseOption
            {
                Urls = ["http://a:8080", "http://b:8080"],
                Name = "leases",
                CertificatePath = @"C:\certs\client.pfx",
                HeartbeatTimeout = TimeSpan.FromSeconds(60),
                HeartbeatInterval = TimeSpan.FromSeconds(6),
                LeaseOperationTimeout = TimeSpan.FromSeconds(10)
            }));

            Assert.Equal(typeof(RavenDbLease), Type.GetType(config.GetString("lease-class")));
            Assert.Equal(["http://a:8080", "http://b:8080"], config.GetStringList("urls"));
            Assert.Equal("leases", config.GetString("name"));
            Assert.Equal(@"C:\certs\client.pfx", config.GetString("certificate-path"));
            Assert.Equal(TimeSpan.FromSeconds(60), config.GetTimeSpan("heartbeat-timeout"));
            Assert.Equal(TimeSpan.FromSeconds(6), config.GetTimeSpan("heartbeat-interval"));
            Assert.Equal(TimeSpan.FromSeconds(10), config.GetTimeSpan("lease-operation-timeout"));
        }

        [Fact]
        public void Unset_options_should_keep_the_defaults()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(["http://a:8080"], "leases"));

            Assert.Equal(["http://a:8080"], config.GetStringList("urls"));
            Assert.Equal("leases", config.GetString("name"));
            Assert.Equal(TimeSpan.FromSeconds(120), config.GetTimeSpan("heartbeat-timeout"));
            Assert.Equal(TimeSpan.FromSeconds(15), config.GetTimeSpan("lease-operation-timeout"));

            // The timing settings Akka builds from the section: the interval defaults to max(5s, timeout / 10)
            var timeouts = TimeoutSettings.Create(config);
            Assert.Equal(TimeSpan.FromSeconds(12), timeouts.HeartbeatInterval);
        }

        [Fact]
        public void Configure_action_should_set_the_options()
        {
            var config = LeaseConfig(builder => builder.WithRavenDbLease(options =>
            {
                options.Urls = ["http://a:8080"];
                options.Name = "leases";
            }));

            Assert.Equal("leases", config.GetString("name"));
            Assert.Equal(typeof(RavenDbLease), Type.GetType(config.GetString("lease-class")));
        }

        [Fact]
        public async Task Lease_should_use_the_shared_store_named_in_the_options()
        {
            using var store = NewDatabase();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-lease-spec", builder => builder
                    .WithRavenDbStore("leases", store.Urls, store.Database)
                    .WithRavenDbLease(options => options.StoreName = "leases")))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                Assert.Equal("leases", system.Settings.Config.GetString($"{RavenDbLeaseSettings.ConfigPath}.store-name"));

                var lease = LeaseProvider.Get(system).GetLease("test-lease", RavenDbLeaseSettings.ConfigPath, "owner-1");
                Assert.True(await lease.Acquire());

                // The lease used the shared store, which sent the requests
                Assert.True(RavenDbStores.Get(system).GetStore("leases").GetRequestExecutor().NumberOfServerRequests > 0);
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Fact]
        public async Task Lease_configured_with_hosting_should_be_acquired()
        {
            using var store = NewDatabase();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-lease-spec",
                    builder => builder.WithRavenDbLease(store.Urls, store.Database)))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                var lease = LeaseProvider.Get(system).GetLease("test-lease", RavenDbLeaseSettings.ConfigPath, "owner-1");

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

using Akka.Actor;
using Akka.Hosting;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Akka.Discovery.RavenDb.Tests
{
    using Config = Akka.Configuration.Config;

    public class RavenDbDiscoveryHostingSpec : RavenDbTestBase
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

        private static Config HostingConfig(Action<AkkaConfigurationBuilder> configure)
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
            configure(builder);
            Assert.True(builder.Configuration.HasValue);
            return builder.Configuration.Value;
        }

        // Reads the settings the way RavenDbServiceDiscovery does, so the test checks the HOCON keys too
        private static RavenDbDiscoverySettings ReadSettings(Config config, string method = "ravendb")
            => RavenDbDiscoverySettings.Create(config, config.GetConfig($"akka.discovery.{method}"));

        [Fact]
        public void Options_should_be_written_to_the_discovery_section()
        {
            var config = HostingConfig(builder => builder.WithRavenDbDiscovery(new RavenDbDiscoveryOptions
            {
                ReadOnly = true,
                HostName = "node-1.shop",
                Port = 18558,
                ServiceName = "shop",
                Urls = ["http://a:8080", "http://b:8080"],
                Name = "discovery",
                CertificatePath = @"C:\certs\client.pfx",
                Ttl = TimeSpan.FromMinutes(5),
                TtlHeartbeatInterval = TimeSpan.FromSeconds(20),
                StaleTtlThreshold = TimeSpan.FromSeconds(70),
                OperationTimeout = TimeSpan.FromSeconds(7),
                RetryBackoff = TimeSpan.FromSeconds(1),
                MaximumRetryBackoff = TimeSpan.FromSeconds(9)
            }));

            Assert.Equal(typeof(RavenDbServiceDiscovery), Type.GetType(config.GetString("akka.discovery.ravendb.class")));

            var settings = ReadSettings(config);
            Assert.True(settings.ReadOnly);
            Assert.Equal("node-1.shop", settings.HostName);
            Assert.Equal(18558, settings.Port);
            Assert.Equal("shop", settings.ServiceName);
            Assert.Equal(["http://a:8080", "http://b:8080"], settings.Urls);
            Assert.Equal("discovery", settings.DatabaseName);
            Assert.Equal(@"C:\certs\client.pfx", settings.CertificatePath);
            Assert.Equal(TimeSpan.FromMinutes(5), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(20), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(70), settings.StaleTtlThreshold);
            Assert.Equal(TimeSpan.FromSeconds(7), settings.OperationTimeout);
            Assert.Equal(TimeSpan.FromSeconds(1), settings.RetryBackoff);
            Assert.Equal(TimeSpan.FromSeconds(9), settings.MaximumRetryBackoff);
        }

        [Fact]
        public void Unset_options_should_keep_the_defaults()
        {
            var config = HostingConfig(builder => builder.WithRavenDbDiscovery(["http://a:8080"], "discovery"));

            Assert.Equal("ravendb", config.GetString("akka.discovery.method"));

            var settings = ReadSettings(config);
            Assert.Equal(["http://a:8080"], settings.Urls);
            Assert.Equal("discovery", settings.DatabaseName);
            Assert.False(settings.ReadOnly);
            Assert.Equal("default", settings.ServiceName);
            Assert.Equal(8558, settings.Port);
            Assert.Null(settings.CertificatePath);
            Assert.Equal(TimeSpan.FromMinutes(2), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(30), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(90), settings.EffectiveStaleTtlThreshold);
            Assert.Equal(TimeSpan.FromSeconds(10), settings.OperationTimeout);
        }

        [Fact]
        public void Configure_action_should_set_the_options()
        {
            var config = HostingConfig(builder => builder.WithRavenDbDiscovery(options =>
            {
                options.Urls = ["http://a:8080"];
                options.Name = "discovery";
                options.ServiceName = "shop";
            }));

            var settings = ReadSettings(config);
            Assert.Equal("discovery", settings.DatabaseName);
            Assert.Equal("shop", settings.ServiceName);
        }

        [Fact]
        public void Custom_config_path_should_write_its_own_section_and_method()
        {
            var config = HostingConfig(builder => builder.WithRavenDbDiscovery(new RavenDbDiscoveryOptions
            {
                ConfigPath = "my-ravendb",
                Urls = ["http://a:8080"],
                Name = "discovery"
            }));

            Assert.Equal("my-ravendb", config.GetString("akka.discovery.method"));
            Assert.Equal(typeof(RavenDbServiceDiscovery), Type.GetType(config.GetString("akka.discovery.my-ravendb.class")));
            Assert.Equal("discovery", ReadSettings(config, "my-ravendb").DatabaseName);
        }

        [Fact]
        public void Not_default_plugin_should_not_set_the_discovery_method()
        {
            var config = HostingConfig(builder => builder.WithRavenDbDiscovery(new RavenDbDiscoveryOptions
            {
                IsDefaultPlugin = false,
                Urls = ["http://a:8080"],
                Name = "discovery"
            }));

            Assert.False(config.HasPath("akka.discovery.method"));
            Assert.Equal(typeof(RavenDbServiceDiscovery), Type.GetType(config.GetString("akka.discovery.ravendb.class")));
        }

        [Theory]
        [InlineData("ravendb")]
        [InlineData("my-ravendb")]
        public async Task Discovery_configured_with_hosting_should_find_this_node(string configPath)
        {
            using var store = NewDatabase();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-discovery-spec",
                    builder => builder.WithRavenDbDiscovery(new RavenDbDiscoveryOptions
                    {
                        ConfigPath = configPath,
                        Urls = store.Urls,
                        Name = store.Database,
                        ServiceName = "shop",
                        HostName = "127.0.0.1",
                        Port = 18558
                    })))
                .Build();
            await host.StartAsync();

            try
            {
                // The default discovery method is the one Cluster Bootstrap uses
                var system = host.Services.GetRequiredService<ActorSystem>();
                await AssertFindsThisNodeAsync(Assert.IsType<RavenDbServiceDiscovery>(Discovery.Get(system).Default));
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Fact]
        public async Task Discovery_should_use_the_shared_store_named_in_the_options()
        {
            using var store = NewDatabase();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-discovery-spec", builder => builder
                    .WithRavenDbStore("discovery", store.Urls, store.Database)
                    .WithRavenDbDiscovery(options =>
                    {
                        options.StoreName = "discovery";
                        options.ServiceName = "shop";
                        options.HostName = "127.0.0.1";
                        options.Port = 18558;
                    })))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                Assert.Equal("discovery", ReadSettings(system.Settings.Config).StoreName);

                await AssertFindsThisNodeAsync(Discovery.Get(system).Default);
            }
            finally
            {
                await host.StopAsync();
            }
        }

        // The node registers in the background, so the first lookups may be empty
        private static async Task AssertFindsThisNodeAsync(ServiceDiscovery discovery)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            ServiceDiscovery.Resolved resolved;
            while ((resolved = await discovery.Lookup(new Lookup("shop"), TimeSpan.FromSeconds(3))).Addresses.IsEmpty)
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Timed out after {WaitTimeout} waiting for this node to register");

                await Task.Delay(200);
            }

            var target = Assert.Single(resolved.Addresses);
            Assert.Equal("127.0.0.1", target.Host);
            Assert.Equal(18558, target.Port);
        }
    }
}

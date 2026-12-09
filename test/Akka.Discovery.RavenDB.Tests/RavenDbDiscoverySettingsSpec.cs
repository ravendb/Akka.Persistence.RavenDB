using System.Net;
using Akka.Configuration;

namespace Akka.Discovery.RavenDb.Tests
{
    public class RavenDbDiscoverySettingsSpec
    {
        private const string Connection = """
            urls = ["http://localhost:8080"]
            name = "AkkaDiscovery"
            """;

        private static RavenDbDiscoverySettings Create(string discovery, string system = "")
            => RavenDbDiscoverySettings.Create(ConfigurationFactory.ParseString(system), ConfigurationFactory.ParseString(discovery));

        [Fact]
        public void Default_configuration_should_have_expected_values()
        {
            var config = RavenDbDiscoverySettings.DefaultConfiguration.GetConfig(RavenDbDiscoverySettings.ConfigPath);

            Assert.Equal("Akka.Discovery.RavenDb.RavenDbServiceDiscovery, Akka.Discovery.RavenDb", config.GetString("class"));
            Assert.Equal("", config.GetString("store-name"));
            Assert.Empty(config.GetStringList("urls"));
            Assert.Equal("", config.GetString("name"));
        }

        [Fact]
        public void Store_name_should_win_over_the_own_connection()
        {
            var settings = Create("""
                                  store-name = "discovery"
                                  urls = ["http://localhost:8080"]
                                  certificate-path = "C:\\certs\\client.pfx"
                                  """);

            Assert.Equal("discovery", settings.StoreName);
            Assert.Empty(settings.Urls);
            Assert.Null(settings.DatabaseName);
            Assert.Null(settings.CertificatePath);
        }

        [Fact]
        public void No_connection_should_mean_the_default_store()
        {
            var settings = Create("");

            Assert.Null(settings.StoreName);
            Assert.Empty(settings.Urls);
            Assert.Null(settings.DatabaseName);
        }

        [Fact]
        public void Defaults_should_be_used_for_unset_values()
        {
            var settings = Create(Connection);

            Assert.False(settings.ReadOnly);
            Assert.Equal("default", settings.ServiceName);
            Assert.Equal(Dns.GetHostName(), settings.HostName);
            Assert.Equal(8558, settings.Port);
            Assert.Equal(["http://localhost:8080"], settings.Urls);
            Assert.Equal("AkkaDiscovery", settings.DatabaseName);
            Assert.Null(settings.CertificatePath);
            Assert.Equal(TimeSpan.FromMinutes(2), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(30), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.Zero, settings.StaleTtlThreshold);
            Assert.Equal(TimeSpan.FromSeconds(90), settings.EffectiveStaleTtlThreshold);
            Assert.Equal(TimeSpan.FromSeconds(10), settings.OperationTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(500), settings.RetryBackoff);
            Assert.Equal(TimeSpan.FromSeconds(5), settings.MaximumRetryBackoff);
        }

        [Fact]
        public void Should_read_all_settings()
        {
            var settings = Create("""
                read-only = true
                public-hostname = "node-1.example.com"
                public-port = 18558
                service-name = "shop"
                urls = ["http://a:8080", "http://b:8080"]
                name = "Discovery"
                certificate-path = "C:\\certs\\client.pfx"
                ttl = 60s
                ttl-heartbeat-interval = 10s
                stale-ttl-threshold = 25s
                operation-timeout = 3s
                retry-backoff = 100ms
                max-retry-backoff = 1s
                """);

            Assert.True(settings.ReadOnly);
            Assert.Equal("node-1.example.com", settings.HostName);
            Assert.Equal(18558, settings.Port);
            Assert.Equal("shop", settings.ServiceName);
            Assert.Equal(["http://a:8080", "http://b:8080"], settings.Urls);
            Assert.Equal("Discovery", settings.DatabaseName);
            Assert.Equal("C:\\certs\\client.pfx", settings.CertificatePath);
            Assert.Equal(TimeSpan.FromSeconds(60), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(10), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(25), settings.EffectiveStaleTtlThreshold);
            Assert.Equal(TimeSpan.FromSeconds(3), settings.OperationTimeout);
            Assert.Equal(TimeSpan.FromMilliseconds(100), settings.RetryBackoff);
            Assert.Equal(TimeSpan.FromSeconds(1), settings.MaximumRetryBackoff);
        }

        [Fact]
        public void Host_name_should_fall_back_to_the_remoting_public_host_name()
        {
            var settings = Create(Connection, "akka.remote.dot-netty.tcp.public-hostname = \"remote-host\"");

            Assert.Equal("remote-host", settings.HostName);
        }

        [Fact]
        public void Own_host_name_should_win_over_the_remoting_public_host_name()
        {
            var settings = Create(Connection + "\npublic-hostname = \"own-host\"", "akka.remote.dot-netty.tcp.public-hostname = \"remote-host\"");

            Assert.Equal("own-host", settings.HostName);
        }

        [Fact]
        public void Default_stale_threshold_should_not_exceed_the_ttl()
        {
            // 3 x 50s = 150s is more than the ttl, so the ttl is used
            var settings = Create(Connection + "\nttl = 120s\nttl-heartbeat-interval = 50s");

            Assert.Equal(TimeSpan.FromSeconds(120), settings.EffectiveStaleTtlThreshold);
        }

        [Fact]
        public void Settings_should_be_read_from_the_default_section_of_the_system_configuration()
        {
            var system = ConfigurationFactory.ParseString($$"""
                akka.discovery.ravendb {
                    {{Connection}}
                    service-name = "shop"
                }
                """);

            var settings = RavenDbDiscoverySettings.Create(system);

            Assert.Equal("shop", settings.ServiceName);
            Assert.Equal("AkkaDiscovery", settings.DatabaseName);
        }

        [Theory]
        [InlineData("name = \"AkkaDiscovery\"", "urls")]
        [InlineData("urls = [\"http://localhost:8080\"]", "name")]
        [InlineData(Connection + "\nservice-name = \"\"", "service-name")]
        [InlineData(Connection + "\npublic-port = 0", "public-port")]
        [InlineData(Connection + "\npublic-port = 65536", "public-port")]
        [InlineData(Connection + "\nttl = 0s", "ttl")]
        [InlineData(Connection + "\nttl-heartbeat-interval = 2m", "ttl-heartbeat-interval")]
        [InlineData(Connection + "\nstale-ttl-threshold = 30s", "stale-ttl-threshold")]
        [InlineData(Connection + "\noperation-timeout = 0s", "operation-timeout")]
        [InlineData(Connection + "\nretry-backoff = 0s", "retry-backoff")]
        [InlineData(Connection + "\nmax-retry-backoff = 100ms", "max-retry-backoff")]
        public void Invalid_settings_should_throw(string discovery, string key)
        {
            var exception = Assert.Throws<ConfigurationException>(() => Create(discovery));

            Assert.Contains($"'{key}'", exception.Message);
        }
    }
}

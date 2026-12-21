using System.Net;
using Akka.Configuration;

namespace Akka.Discovery.RavenDb.Tests
{
    public class RavenDbDiscoverySettingsSpec
    {
        private static RavenDbDiscoverySettings Create(string discovery, string system = "")
            => RavenDbDiscoverySettings.Create(ConfigurationFactory.ParseString(system), ConfigurationFactory.ParseString(discovery));

        [Fact]
        public void Default_configuration_should_have_expected_values()
        {
            var config = RavenDbDiscoverySettings.DefaultConfiguration.GetConfig(RavenDbDiscoverySettings.ConfigPath);

            Assert.Equal("Akka.Discovery.RavenDb.RavenDbServiceDiscovery, Akka.Discovery.RavenDb", config.GetString("class"));
        }

        [Fact]
        public void Defaults_should_be_used_for_unset_values()
        {
            var settings = Create("");

            Assert.False(settings.ReadOnly);
            Assert.Equal("default", settings.ServiceName);
            Assert.Equal(Dns.GetHostName(), settings.HostName);
            Assert.Equal(8558, settings.Port);
            Assert.Equal(TimeSpan.FromSeconds(90), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(30), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(10), settings.OperationTimeout);
        }

        [Fact]
        public void Should_read_all_settings()
        {
            var settings = Create("""
                read-only = true
                public-hostname = "node-1.example.com"
                public-port = 18558
                service-name = "shop"
                ttl = 60s
                ttl-heartbeat-interval = 10s
                operation-timeout = 3s
                """);

            Assert.True(settings.ReadOnly);
            Assert.Equal("node-1.example.com", settings.HostName);
            Assert.Equal(18558, settings.Port);
            Assert.Equal("shop", settings.ServiceName);
            Assert.Equal(TimeSpan.FromSeconds(60), settings.Ttl);
            Assert.Equal(TimeSpan.FromSeconds(10), settings.TtlHeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(3), settings.OperationTimeout);
        }

        [Fact]
        public void Host_name_should_fall_back_to_the_remoting_public_host_name()
        {
            var settings = Create("", "akka.remote.dot-netty.tcp.public-hostname = \"remote-host\"");

            Assert.Equal("remote-host", settings.HostName);
        }

        [Fact]
        public void Own_host_name_should_win_over_the_remoting_public_host_name()
        {
            var settings = Create("public-hostname = \"own-host\"", "akka.remote.dot-netty.tcp.public-hostname = \"remote-host\"");

            Assert.Equal("own-host", settings.HostName);
        }

        [Fact]
        public void Settings_should_be_read_from_the_default_section_of_the_system_configuration()
        {
            var system = ConfigurationFactory.ParseString("""akka.discovery.ravendb.service-name = "shop" """);

            var settings = RavenDbDiscoverySettings.Create(system);

            Assert.Equal("shop", settings.ServiceName);
        }

        [Theory]
        [InlineData("service-name = \"\"", "service-name")]
        [InlineData("public-port = 0", "public-port")]
        [InlineData("public-port = 65536", "public-port")]
        [InlineData("ttl = 0s", "ttl")]
        [InlineData("ttl-heartbeat-interval = 2m", "ttl-heartbeat-interval")]
        [InlineData("ttl-heartbeat-interval = 90s", "ttl-heartbeat-interval")]
        [InlineData("ttl-heartbeat-interval = 46s", "ttl-heartbeat-interval")]
        [InlineData("operation-timeout = 0s", "operation-timeout")]
        public void Invalid_settings_should_throw(string discovery, string key)
        {
            var exception = Assert.Throws<ConfigurationException>(() => Create(discovery));

            Assert.Contains($"'{key}'", exception.Message);
        }
    }
}

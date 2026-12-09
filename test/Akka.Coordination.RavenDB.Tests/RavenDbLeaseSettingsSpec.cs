using Akka.Configuration;

namespace Akka.Coordination.RavenDb.Tests
{
    public class RavenDbLeaseSettingsSpec
    {
        private static readonly Config Default = ConfigurationFactory
            .FromResource<RavenDbLeaseSettings>("Akka.Coordination.RavenDb.reference.conf")
            .GetConfig(RavenDbLeaseSettings.ConfigPath);

        [Fact]
        public void Default_configuration_should_have_expected_values()
        {
            Assert.Equal("Akka.Coordination.RavenDb.RavenDbLease, Akka.Coordination.RavenDb", Default.GetString("lease-class"));
            Assert.Equal("", Default.GetString("store-name"));
            Assert.Empty(Default.GetStringList("urls"));
            Assert.Equal("", Default.GetString("name"));

            var timeouts = TimeoutSettings.Create(Default);
            Assert.Equal(TimeSpan.FromSeconds(120), timeouts.HeartbeatTimeout);
            Assert.Equal(TimeSpan.FromSeconds(12), timeouts.HeartbeatInterval);
            Assert.Equal(TimeSpan.FromSeconds(15), timeouts.OperationTimeout);
        }

        [Fact]
        public void Should_read_connection_settings()
        {
            var settings = RavenDbLeaseSettings.Create(WithFallback("""
                                                                    urls = ["http://localhost:8080", "http://localhost:8081"]
                                                                    name = "AkkaLeases"
                                                                    certificate-path = "C:\\certs\\client.pfx"
                                                                    """));

            Assert.Equal(["http://localhost:8080", "http://localhost:8081"], settings.Urls);
            Assert.Equal("AkkaLeases", settings.Name);
            Assert.Equal("C:\\certs\\client.pfx", settings.CertificatePath);
        }

        [Fact]
        public void Should_have_no_certificate_by_default()
        {
            var settings = RavenDbLeaseSettings.Create(WithFallback("""
                                                                    urls = ["http://localhost:8080"]
                                                                    name = "AkkaLeases"
                                                                    """));

            Assert.Null(settings.CertificatePath);
        }

        [Fact]
        public void Should_throw_when_urls_are_missing()
        {
            var e = Assert.Throws<ConfigurationException>(() => RavenDbLeaseSettings.Create(WithFallback("""name = "AkkaLeases" """)));

            Assert.Equal("RavenDB lease setting 'urls' must contain at least one URL", e.Message);
        }

        [Fact]
        public void Should_throw_when_name_is_missing()
        {
            var e = Assert.Throws<ConfigurationException>(() => RavenDbLeaseSettings.Create(WithFallback("""urls = ["http://localhost:8080"]""")));

            Assert.Equal("RavenDB lease setting 'name' must be provided", e.Message);
        }

        [Fact]
        public void Store_name_should_win_over_the_own_connection()
        {
            var settings = RavenDbLeaseSettings.Create(WithFallback("""
                                                                    store-name = "leases"
                                                                    urls = ["http://localhost:8080"]
                                                                    """));

            Assert.Equal("leases", settings.StoreName);
            Assert.Empty(settings.Urls);
            Assert.Null(settings.Name);
            Assert.Null(settings.CertificatePath);
        }

        [Fact]
        public void No_connection_should_mean_the_default_store()
        {
            var settings = RavenDbLeaseSettings.Create(Default);

            Assert.Null(settings.StoreName);
            Assert.Empty(settings.Urls);
            Assert.Null(settings.Name);
        }

        private static Config WithFallback(string hocon) => ConfigurationFactory.ParseString(hocon).WithFallback(Default);
    }
}

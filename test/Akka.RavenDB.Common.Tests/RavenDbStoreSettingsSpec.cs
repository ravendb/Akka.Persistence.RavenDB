using Akka.Configuration;

namespace Akka.RavenDb.Common.Tests
{
    public class RavenDbStoreSettingsSpec
    {
        private static RavenDbStoreSettings? Get(string hocon, string storeName = RavenDbStoreSettings.DefaultStoreName)
            => RavenDbStoreSettings.Get(ConfigurationFactory.ParseString(hocon), storeName);

        [Fact]
        public void Default_store_should_be_read()
        {
            var settings = Get("""
                akka.ravendb.stores.default {
                    urls = ["http://a:8080", "http://b:8080"]
                    name = "Akka"
                    certificate-path = "client.pfx"
                }
                """);

            Assert.NotNull(settings);
            Assert.Equal(["http://a:8080", "http://b:8080"], settings.Urls);
            Assert.Equal("Akka", settings.DatabaseName);
            Assert.Equal("client.pfx", settings.CertificatePath);
        }

        [Fact]
        public void Named_store_should_be_read_next_to_the_default_one()
        {
            const string hocon = """
                akka.ravendb.stores {
                    default { urls = ["http://a:8080"], name = "Akka" }
                    analytics-2 { urls = ["http://b:8080"], name = "Analytics" }
                }
                """;

            Assert.Equal("Akka", Get(hocon)!.DatabaseName);
            Assert.Equal("Analytics", Get(hocon, "analytics-2")!.DatabaseName);
        }

        [Theory]
        [InlineData("")]
        [InlineData("akka.ravendb.stores {}")]
        [InlineData("akka.ravendb.stores.other { urls = [\"http://a:8080\"], name = \"Akka\" }")]
        public void Store_that_is_not_configured_should_be_null(string hocon)
        {
            Assert.Null(Get(hocon));
        }

        [Fact]
        public void Missing_certificate_path_should_mean_no_certificate()
        {
            var settings = Get("""akka.ravendb.stores.default { urls = ["http://a:8080"], name = "Akka", certificate-path = "" }""");

            Assert.Null(settings!.CertificatePath);
        }

        [Theory]
        [InlineData("""name = "Akka" """, "RavenDB store 'default' setting 'urls' must contain at least one URL")]
        [InlineData("""urls = [], name = "Akka" """, "RavenDB store 'default' setting 'urls' must contain at least one URL")]
        [InlineData("""urls = ["http://a:8080"]""", "RavenDB store 'default' setting 'name' must be provided")]
        [InlineData("", "RavenDB store 'default' setting 'urls' must contain at least one URL")]
        public void Store_without_a_connection_should_throw(string store, string expectedMessage)
        {
            var e = Assert.Throws<ConfigurationException>(() => Get($"akka.ravendb.stores.default {{ {store} }}"));

            Assert.Equal(expectedMessage, e.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData("my.store")]
        [InlineData("my store")]
        [InlineData("\"quoted\"")]
        public void Invalid_store_name_should_throw(string storeName)
        {
            var e = Assert.Throws<ConfigurationException>(() => Get("", storeName));

            Assert.Contains("store name", e.Message);
        }

        [Fact]
        public void Settings_created_in_code_should_check_the_connection()
        {
            Assert.Throws<ArgumentException>(() => new RavenDbStoreSettings([], "Akka"));
            Assert.Throws<ArgumentException>(() => new RavenDbStoreSettings(["http://a:8080"], " "));
            Assert.Null(new RavenDbStoreSettings(["http://a:8080"], "Akka", " ").CertificatePath);
        }
    }
}

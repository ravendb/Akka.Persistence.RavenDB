using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Http;

namespace Akka.RavenDb.Common.Tests
{
    // A store connects on its first request, so these tests need no RavenDB server
    public class RavenDbStoresHostingSpec
    {
        private const string Url = "http://127.0.0.1:1";

        [Fact]
        public void Store_should_be_written_to_the_stores_section()
        {
            var builder = NewBuilder()
                .WithRavenDbStore(["http://a:8080", "http://b:8080"], "Akka")
                .WithRavenDbStore("secured", ["https://a:443"], "Secured", @"C:\certs\client.pfx");

            var config = builder.Configuration.Value;
            var store = RavenDbStoreSettings.Get(config, RavenDbStoreSettings.DefaultStoreName)!;
            Assert.Equal(["http://a:8080", "http://b:8080"], store.Urls);
            Assert.Equal("Akka", store.DatabaseName);
            Assert.Null(store.CertificatePath);

            var secured = RavenDbStoreSettings.Get(config, "secured")!;
            Assert.Equal(["https://a:443"], secured.Urls);
            Assert.Equal("Secured", secured.DatabaseName);
            Assert.Equal(@"C:\certs\client.pfx", secured.CertificatePath);

            Assert.Empty(builder.Setups.OfType<RavenDbStoresSetup>());
        }

        [Fact]
        public void Store_that_is_already_configured_should_throw()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" }.Initialize();

            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore([Url], "Akka").WithRavenDbStore([Url], "Other"));
            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore([Url], "Akka").WithRavenDbStore(appStore));
            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore(appStore).WithRavenDbStore(appStore));
            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore(appStore).WithRavenDbStore([Url], "Akka", configureConventions: _ => { }));
        }

        [Fact]
        public void Invalid_store_should_throw()
        {
            Assert.Throws<ConfigurationException>(() => NewBuilder().WithRavenDbStore("my.store", [Url], "Akka"));
            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore([], "Akka"));
            Assert.Throws<ArgumentException>(() => NewBuilder().WithRavenDbStore([Url], ""));
        }

        [Fact]
        public async Task Host_should_share_the_stores_it_was_given()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" }.Initialize();
            var appStoreDisposed = false;
            appStore.AfterDispose += (_, _) => appStoreDisposed = true;

            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("hosting-stores-spec", builder => builder
                    .WithRavenDbStore([Url], "Akka")
                    .WithRavenDbStore("custom", [Url], "Akka", configureConventions: c => c.MaxNumberOfRequestsPerSession = 7)
                    .WithRavenDbStore("app", appStore)))
                .Build();
            await host.StartAsync();

            var createdDisposed = false;
            try
            {
                var stores = RavenDbStores.Get(host.Services.GetRequiredService<ActorSystem>());

                var created = stores.GetStore(RavenDbStoreSettings.DefaultStoreName);
                created.AfterDispose += (_, _) => createdDisposed = true;
                Assert.Equal([Url], created.Urls);
                Assert.Equal("Akka", created.Database);
                Assert.Equal(LoadBalanceBehavior.UseSessionContext, created.Conventions.LoadBalanceBehavior);

                var custom = stores.GetStore("custom");
                Assert.NotSame(created, custom);
                Assert.Equal(7, custom.Conventions.MaxNumberOfRequestsPerSession);

                Assert.Same(appStore, stores.GetStore("app"));
            }
            finally
            {
                await host.StopAsync();
            }

            Assert.True(createdDisposed);
            Assert.False(appStoreDisposed);
        }

        private static AkkaConfigurationBuilder NewBuilder() => new(new ServiceCollection(), "test");
    }
}

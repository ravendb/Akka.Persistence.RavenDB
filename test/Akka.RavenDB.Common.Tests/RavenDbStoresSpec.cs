using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Raven.Client.Documents;
using Raven.Client.Http;

namespace Akka.RavenDb.Common.Tests
{
    // A store connects on its first request, so these tests need no RavenDB server
    public class RavenDbStoresSpec : IAsyncLifetime
    {
        private const string Url = "http://127.0.0.1:1";
        private readonly List<ActorSystem> _systems = new();

        [Fact]
        public void Configured_store_should_be_created_on_first_use_and_reused()
        {
            var stores = CreateStores(StoreConfig("default", "Akka"));

            var store = stores.GetStore(RavenDbStoreSettings.DefaultStoreName);

            Assert.Same(store, stores.GetStore(RavenDbStoreSettings.DefaultStoreName));
            Assert.Equal([Url], store.Urls);
            Assert.Equal("Akka", store.Database);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, store.Conventions.LoadBalanceBehavior);
        }

        [Fact]
        public void Stores_with_the_same_connection_should_share_one_instance()
        {
            var stores = CreateStores(StoreConfig("default", "Akka") + StoreConfig("analytics", "Akka"));

            var store = stores.GetStore("default");

            Assert.Same(store, stores.GetStore("analytics"));
            Assert.Same(store, stores.GetStore(new RavenDbStoreSettings([Url], "Akka")));
        }

        [Fact]
        public void Connection_should_ignore_the_database_name_case_and_the_url_order_and_trailing_slashes()
        {
            var stores = CreateStores(StoreConfig("default", "Akka"));
            var other = "http://127.0.0.1:2";

            var store = stores.GetStore("default");

            Assert.Same(store, stores.GetStore(new RavenDbStoreSettings([Url + "/"], "AKKA")));
            Assert.Same(stores.GetStore(new RavenDbStoreSettings([Url, other], "Akka")), stores.GetStore(new RavenDbStoreSettings([other, Url], "akka")));
        }

        [Fact]
        public void Stores_with_another_connection_should_not_share()
        {
            var stores = CreateStores(StoreConfig("default", "Akka") + StoreConfig("analytics", "Analytics"));

            var store = stores.GetStore("default");

            Assert.NotSame(store, stores.GetStore("analytics"));
            Assert.NotSame(store, stores.GetStore(new RavenDbStoreSettings(["http://127.0.0.1:2"], "Akka")));
        }

        [Fact]
        public void Store_that_is_not_configured_should_be_missing()
        {
            var stores = CreateStores(StoreConfig("analytics", "Akka"));

            Assert.Null(stores.FindStore("default"));
            var ex = Assert.Throws<ConfigurationException>(() => stores.GetStore("default"));
            Assert.Contains("'akka.ravendb.stores.default'", ex.Message);
        }

        [Fact]
        public void Invalid_store_name_should_throw()
        {
            var stores = CreateStores("");

            Assert.Throws<ConfigurationException>(() => stores.FindStore("my.store"));
        }

        [Fact]
        public async Task Store_of_the_application_should_be_shared_and_never_disposed()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" }.Initialize();
            var disposed = false;
            appStore.AfterDispose += (_, _) => disposed = true;

            var system = CreateSystem(StoreConfig("analytics", "Akka"), new RavenDbStoresSetup().AddStore("default", appStore));
            var stores = RavenDbStores.Get(system);

            Assert.Same(appStore, stores.GetStore("default"));
            Assert.NotSame(appStore, stores.GetStore("analytics"));

            await system.Terminate();
            Assert.False(disposed);
        }

        [Fact]
        public async Task Created_stores_should_be_disposed_when_the_actor_system_terminates()
        {
            var system = CreateSystem(StoreConfig("default", "Akka") + StoreConfig("analytics", "Analytics"));
            var stores = RavenDbStores.Get(system);
            var disposed = 0;
            stores.GetStore("default").AfterDispose += (_, _) => disposed++;
            stores.GetStore("analytics").AfterDispose += (_, _) => disposed++;

            await system.Terminate();

            Assert.Equal(2, disposed);
            Assert.Throws<ObjectDisposedException>(() => stores.GetStore("default"));
            Assert.Throws<ObjectDisposedException>(() => stores.GetStore(new RavenDbStoreSettings([Url], "Akka")));
        }

        [Fact]
        public async Task Store_that_fails_to_dispose_should_not_keep_the_other_stores_from_being_disposed()
        {
            var system = CreateSystem(StoreConfig("default", "Akka") + StoreConfig("analytics", "Analytics"));
            var stores = RavenDbStores.Get(system);
            stores.GetStore("default").AfterDispose += (_, _) => throw new InvalidOperationException("dispose fails");
            var disposed = false;
            stores.GetStore("analytics").AfterDispose += (_, _) => disposed = true;

            await system.Terminate();

            Assert.True(disposed);
        }

        [Fact]
        public void Conventions_of_the_setup_should_apply_only_to_their_store()
        {
            var setup = new RavenDbStoresSetup().ConfigureConventions("custom", c => c.MaxNumberOfRequestsPerSession = 7);
            var stores = RavenDbStores.Get(CreateSystem(StoreConfig("default", "Akka") + StoreConfig("custom", "Akka"), setup));

            var custom = stores.GetStore("custom");
            var plain = stores.GetStore("default");

            Assert.NotSame(plain, custom);
            Assert.Equal(7, custom.Conventions.MaxNumberOfRequestsPerSession);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, custom.Conventions.LoadBalanceBehavior);
            Assert.NotEqual(7, plain.Conventions.MaxNumberOfRequestsPerSession);
            Assert.Same(custom, stores.GetStore("custom"));
        }

        [Fact]
        public void Store_that_failed_to_be_created_should_be_created_again_on_the_next_call()
        {
            var calls = 0;
            var setup = new RavenDbStoresSetup().ConfigureConventions("default", _ =>
            {
                if (++calls == 1)
                    throw new InvalidOperationException("first call fails");
            });
            var stores = RavenDbStores.Get(CreateSystem(StoreConfig("default", "Akka"), setup));

            Assert.Throws<InvalidOperationException>(() => stores.GetStore("default"));

            Assert.NotNull(stores.GetStore("default"));
            Assert.Equal(2, calls);
        }

        [Fact]
        public void Store_should_load_its_certificate_and_try_again_when_the_certificate_failed_to_load()
        {
            var certificatePath = Path.Combine(Path.GetTempPath(), $"stores-{Guid.NewGuid():N}.pfx");
            try
            {
                // Initialize() doesn't connect, so an unreachable HTTPS URL is enough
                var connection = new RavenDbStoreSettings(["https://127.0.0.1:1"], "Akka", certificatePath);
                var stores = CreateStores("");

                // The certificate file doesn't exist yet
                Assert.ThrowsAny<Exception>(() => stores.GetStore(connection));

                using (var rsa = RSA.Create(2048))
                {
                    var request = new CertificateRequest("CN=stores-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                    File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx));
                }

                Assert.Equal("CN=stores-test", stores.GetStore(connection).Certificate.Subject);
            }
            finally
            {
                File.Delete(certificatePath);
            }
        }

        [Fact]
        public void Store_in_both_the_configuration_and_the_setup_should_throw()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" }.Initialize();
            var system = CreateSystem(StoreConfig("default", "Akka"), new RavenDbStoresSetup().AddStore("default", appStore));

            var ex = Assert.Throws<ConfigurationException>(() => RavenDbStores.Get(system));
            Assert.Contains("'default' is defined twice", ex.Message);
        }

        [Fact]
        public void Setup_should_reject_invalid_and_repeated_names()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" }.Initialize();
            var setup = new RavenDbStoresSetup().AddStore("default", appStore).ConfigureConventions("custom", _ => { });

            Assert.Throws<ArgumentException>(() => setup.AddStore("my.store", appStore));
            Assert.Throws<ArgumentException>(() => setup.AddStore("default", appStore));
            Assert.Throws<ArgumentException>(() => setup.AddStore("custom", appStore));
            Assert.Throws<ArgumentException>(() => setup.ConfigureConventions("default", _ => { }));
            Assert.Throws<ArgumentNullException>(() => setup.AddStore("other", null!));
        }

        private static string StoreConfig(string storeName, string databaseName)
            => $"akka.ravendb.stores.{storeName} {{ urls = [\"{Url}\"], name = \"{databaseName}\" }}\n";

        private RavenDbStores CreateStores(string config) => RavenDbStores.Get(CreateSystem(config));

        private ActorSystem CreateSystem(string config, RavenDbStoresSetup? setup = null)
        {
            var bootstrap = BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString(config));
            var system = ActorSystem.Create("stores", setup is null ? ActorSystemSetup.Create(bootstrap) : bootstrap.And(setup));
            _systems.Add(system);
            return system;
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => Task.WhenAll(_systems.Select(s => s.Terminate()));
    }
}

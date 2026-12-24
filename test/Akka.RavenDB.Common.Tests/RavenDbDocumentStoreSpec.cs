using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Event;
using Akka.Hosting;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Http;

namespace Akka.RavenDb.Common.Tests
{
    // A store connects on its first request, so these tests need no RavenDB server
    public class RavenDbDocumentStoreSpec : IAsyncLifetime
    {
        private const string Url = "http://127.0.0.1:1";
        private readonly List<ActorSystem> _systems = new();

        [Fact]
        public async Task Configured_store_should_be_created_once_and_disposed_on_termination()
        {
            var system = CreateSystem(StoreConfig("Akka"));
            var shared = RavenDbDocumentStore.Get(system);

            var store = shared.Store;

            Assert.True(shared.IsConfigured);
            Assert.Same(store, RavenDbDocumentStore.Get(system).Store);
            Assert.Equal([Url], store.Urls);
            Assert.Equal("Akka", store.Database);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, store.Conventions.LoadBalanceBehavior);

            await system.Terminate();
            Assert.True(store.WasDisposed);
        }

        [Fact]
        public void Configured_store_should_use_the_configured_conventions()
        {
            var system = CreateSystem($$"""akka.ravendb { urls = ["{{Url}}"], name = "Akka", http-version = "1.1", disable-tcp-compression = true }""");

            var conventions = RavenDbDocumentStore.Get(system).Store.Conventions;

            Assert.Equal(HttpVersion.Version11, conventions.HttpVersion);
            Assert.True(conventions.DisableTcpCompression);
        }

        [Fact]
        public async Task Application_store_should_give_only_its_connection()
        {
            using var certificate = CreateCertificate();
            using var appStore = new DocumentStore { Urls = ["https://127.0.0.1:1"], Database = "App", Certificate = certificate };
            appStore.Conventions.HttpVersion = HttpVersion.Version11;
            appStore.Conventions.DisableTcpCompression = true;
            appStore.Conventions.DisableTopologyUpdates = true;
            appStore.Conventions.HttpClientType = typeof(RavenDbDocumentStoreSpec);
            appStore.Conventions.CreateHttpClient = handler => new HttpClient(handler);
            appStore.Conventions.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes;
            appStore.Conventions.FindCollectionName = _ => "Everything";
            appStore.Initialize();
            var system = CreateSystem("", new RavenDbDocumentStoreSetup(appStore));

            var store = RavenDbDocumentStore.Get(system).Store;

            Assert.Equal(appStore.Urls, store.Urls);
            Assert.Equal("App", store.Database);
            Assert.Same(certificate, store.Certificate);
            Assert.Equal(HttpVersion.Version11, store.Conventions.HttpVersion);
            Assert.True(store.Conventions.DisableTcpCompression);
            Assert.True(store.Conventions.DisableTopologyUpdates);
            Assert.Equal(typeof(RavenDbDocumentStoreSpec), store.Conventions.HttpClientType);
            Assert.Same(appStore.Conventions.CreateHttpClient, store.Conventions.CreateHttpClient);

            Assert.Equal(LoadBalanceBehavior.UseSessionContext, store.Conventions.LoadBalanceBehavior);
            Assert.Equal(OptimisticConcurrencyMode.None, store.Conventions.OptimisticConcurrencyMode);
            Assert.Equal("Users", store.Conventions.FindCollectionName(typeof(User)));

            await system.Terminate();
            Assert.True(store.WasDisposed);
            Assert.False(appStore.WasDisposed);
            Assert.NotEqual(IntPtr.Zero, certificate.Handle);
        }

        [Fact]
        public async Task EnableExpiration_should_skip_an_application_store_without_a_database()
        {
            using var appStore = new DocumentStore { Urls = [Url] };
            appStore.Initialize();
            var system = CreateSystem("", new RavenDbDocumentStoreSetup(appStore));
            using var inbox = Inbox.Create(system);
            system.EventStream.Subscribe(inbox.Receiver, typeof(Warning));

            await RavenDbDocumentStore.Get(system).EnableExpirationAsync();

            // The first warning is this one, so EnableExpirationAsync logged none
            var marker = new Warning("spec", GetType(), "marker");
            system.EventStream.Publish(marker);
            Assert.Same(marker, inbox.Receive(TimeSpan.FromSeconds(5)));
        }

        [Fact]
        public async Task EnableExpiration_should_stop_waiting_for_servers_that_do_not_answer()
        {
            // They accept connections and never answer. The client alone gives up after 15 seconds for each URL
            using var first = new TcpListener(IPAddress.Loopback, 0);
            using var second = new TcpListener(IPAddress.Loopback, 0);
            first.Start();
            second.Start();
            var system = CreateSystem($$"""akka.ravendb { urls = ["http://{{first.LocalEndpoint}}", "http://{{second.LocalEndpoint}}"], name = "Akka" }""");
            using var inbox = Inbox.Create(system);
            system.EventStream.Subscribe(inbox.Receiver, typeof(Warning));

            await RavenDbDocumentStore.Get(system).EnableExpirationAsync().WaitAsync(TimeSpan.FromSeconds(20));

            var warning = Assert.IsAssignableFrom<Warning>(inbox.Receive(TimeSpan.FromSeconds(5)));
            Assert.IsType<TimeoutException>(warning.Cause);
        }

        [Fact]
        public void Missing_store_should_fail_with_a_configuration_exception()
        {
            var shared = RavenDbDocumentStore.Get(CreateSystem(""));

            Assert.False(shared.IsConfigured);
            var ex = Assert.Throws<ConfigurationException>(() => shared.Store);
            Assert.Equal("RavenDB has no shared document store: configure 'akka.ravendb' or pass the store in RavenDbDocumentStoreSetup", ex.Message);
        }

        [Fact]
        public void Store_configured_twice_should_fail_with_a_configuration_exception()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" };
            var system = CreateSystem(StoreConfig("Akka"), new RavenDbDocumentStoreSetup(appStore));

            var ex = Assert.Throws<ConfigurationException>(() => RavenDbDocumentStore.Get(system));
            Assert.Equal("The shared RavenDB store is configured twice: in 'akka.ravendb' and in RavenDbDocumentStoreSetup", ex.Message);
        }

        [Theory]
        [InlineData("akka.ravendb { name = \"Akka\" }", "RavenDB setting 'akka.ravendb.urls' must contain at least one URL")]
        [InlineData("akka.ravendb { urls = [], name = \"Akka\" }", "RavenDB setting 'akka.ravendb.urls' must contain at least one URL")]
        [InlineData("akka.ravendb { urls = [\"http://127.0.0.1:1\"] }", "RavenDB setting 'akka.ravendb.name' must be provided")]
        [InlineData("akka.ravendb { urls = [\"http://127.0.0.1:1\"], name = \" \" }", "RavenDB setting 'akka.ravendb.name' must be provided")]
        [InlineData("akka.ravendb { urls = [\"http://127.0.0.1:1\"], name = \"Akka\", http-version = \"two\" }", "RavenDB setting 'akka.ravendb.http-version' must be a version, for example 1.1")]
        public void Invalid_connection_should_fail_with_a_configuration_exception(string config, string message)
        {
            var system = CreateSystem(config);

            var ex = Assert.Throws<ConfigurationException>(() => RavenDbDocumentStore.Get(system));
            Assert.Equal(message, ex.Message);
        }

        [Fact]
        public void Certificate_should_be_loaded_from_the_certificate_path()
        {
            var certificatePath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.pfx");
            try
            {
                using (var certificate = CreateCertificate())
                    File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx));

                var system = CreateSystem($$"""akka.ravendb { urls = ["https://127.0.0.1:1"], name = "Akka", certificate-path = "{{certificatePath.Replace("\\", "\\\\")}}" }""");

                Assert.Equal("CN=shared-store-test", RavenDbDocumentStore.Get(system).Store.Certificate.Subject);
            }
            finally
            {
                File.Delete(certificatePath);
            }
        }

        [Fact]
        public void Hosting_should_write_the_connection()
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
            builder.WithRavenDbStore([Url, "http://127.0.0.1:2"], "Akka", @"C:\certs\client.pfx");

            var config = builder.Configuration.Value.GetConfig(RavenDbDocumentStore.ConfigPath);
            Assert.Equal([Url, "http://127.0.0.1:2"], config.GetStringList("urls"));
            Assert.Equal("Akka", config.GetString("name"));
            Assert.Equal(@"C:\certs\client.pfx", config.GetString("certificate-path"));
        }

        [Fact]
        public void Hosting_should_pass_the_application_store()
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "App" };
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test");
            builder.WithRavenDbStore(appStore);

            Assert.Same(appStore, Assert.Single(builder.Setups.OfType<RavenDbDocumentStoreSetup>()).Store);
        }

        private sealed class User;

        private static X509Certificate2 CreateCertificate()
        {
            using var rsa = RSA.Create(2048);
            var request = new CertificateRequest("CN=shared-store-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        }

        private static string StoreConfig(string database) => $$"""akka.ravendb { urls = ["{{Url}}"], name = "{{database}}" }""";

        private ActorSystem CreateSystem(string config, Setup? setup = null)
        {
            var bootstrap = BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString(config));
            var system = ActorSystem.Create("shared-store-spec", setup is null ? ActorSystemSetup.Create(bootstrap) : bootstrap.And(setup));
            _systems.Add(system);
            return system;
        }

        public Task InitializeAsync() => Task.CompletedTask;

        public Task DisposeAsync() => Task.WhenAll(_systems.Select(s => s.Terminate()));
    }
}

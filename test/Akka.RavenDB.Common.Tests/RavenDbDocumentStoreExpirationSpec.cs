using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.ServerWide.Operations;
using Raven.Embedded;
using Raven.TestDriver;

namespace Akka.RavenDb.Common.Tests
{
    public class RavenDbDocumentStoreExpirationSpec : RavenTestDriver
    {
        private static readonly ExpirationConfiguration Every36Hours = new() { Disabled = false, DeleteFrequencyInSec = 36 * 60 * 60 };

        static RavenDbDocumentStoreExpirationSpec()
        {
            ConfigureServer(new TestServerOptions
            {
                Licensing = new ServerOptions.LicensingOptions { ThrowOnInvalidOrMissingLicense = false }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EnableExpiration_should_enable_it_when_disabled_or_not_configured(bool disabled)
        {
            using var store = GetDocumentStore();
            if (disabled)
                await store.Maintenance.SendAsync(new ConfigureExpirationOperation(new ExpirationConfiguration { Disabled = true }));
            using var system = CreateSystem(store);

            await RavenDbDocumentStore.Get(system).EnableExpirationAsync();

            Assert.Equal(Every36Hours, await GetExpirationAsync(store));
        }

        [Fact]
        public async Task EnableExpiration_should_keep_an_enabled_configuration()
        {
            using var store = GetDocumentStore();
            var configuration = new ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 48 * 60 * 60, MaxItemsToProcess = 1000 };
            await store.Maintenance.SendAsync(new ConfigureExpirationOperation(configuration));
            using var system = CreateSystem(store);

            await RavenDbDocumentStore.Get(system).EnableExpirationAsync();

            Assert.Equal(configuration, await GetExpirationAsync(store));
        }

        public static TheoryData<string, Action<AkkaConfigurationBuilder, DocumentStore>> HostingConfigurations => new()
        {
            { "connection", (builder, store) => builder.WithRavenDbStore(store.Urls, store.Database) },
            { "application store", (builder, store) => builder.WithRavenDbStore(store) },
            { "HOCON", (builder, store) => builder.AddHocon(StoreConfig(store.Urls[0], store.Database), HoconAddMode.Prepend).WithRavenDbStore() }
        };

        [Theory]
        [MemberData(nameof(HostingConfigurations))]
        public async Task Hosting_should_enable_expiration_before_the_host_is_started(string storeFrom, Action<AkkaConfigurationBuilder, DocumentStore> configure)
        {
            using var store = GetDocumentStore();
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka("expiration-spec", builder => configure(builder, (DocumentStore)store)))
                .Build();

            await host.StartAsync();

            try
            {
                var expiration = await GetExpirationAsync(store);
                Assert.True(Every36Hours.Equals(expiration), $"Store from {storeFrom}: expiration is {expiration?.Disabled}, {expiration?.DeleteFrequencyInSec}");
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Fact]
        public async Task EnableExpiration_should_only_log_a_warning_when_it_fails()
        {
            using var system = ActorSystem.Create("expiration-spec", StoreConfig("http://127.0.0.1:1", "db"));
            using var inbox = Inbox.Create(system);
            system.EventStream.Subscribe(inbox.Receiver, typeof(Warning));

            await RavenDbDocumentStore.Get(system).EnableExpirationAsync();

            var warning = Assert.IsAssignableFrom<Warning>(inbox.Receive(TimeSpan.FromSeconds(5)));
            Assert.StartsWith("Failed to enable document expiration on database db.", warning.Message.ToString());
        }

        private static string StoreConfig(string url, string database)
            => $$"""akka.ravendb { urls = ["{{url}}"], name = "{{database}}" }""";

        private static ActorSystem CreateSystem(IDocumentStore store)
            => ActorSystem.Create("expiration-spec", BootstrapSetup.Create().And(new RavenDbDocumentStoreSetup((DocumentStore)store)));

        private static async Task<ExpirationConfiguration?> GetExpirationAsync(IDocumentStore store)
            => (await store.Maintenance.Server.SendAsync(new GetDatabaseRecordOperation(store.Database))).Expiration;
    }
}

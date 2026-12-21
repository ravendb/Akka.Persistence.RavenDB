using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence.Query;
using Akka.Persistence.RavenDb.Hosting;
using Akka.Persistence.RavenDb.Query;
using Akka.RavenDb.Common;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Session;
using Raven.Client.Http;

namespace Akka.Persistence.RavenDb.Tests
{
    /// <summary>
    /// The shared document store of the actor system (<see cref="RavenDbDocumentStore"/>) and the persistence plugins that use it.
    /// </summary>
    public class RavenDbPersistenceStoreSpec : IClassFixture<RavenDbFixture>
    {
        private const string JournalId = "akka.persistence.journal.ravendb";
        private const string SnapshotStoreId = "akka.persistence.snapshot-store.ravendb";

        // A DocumentStore connects on its first request, so the tests that never send one need no server
        private const string Url = "http://127.0.0.1:1";
        private const string SharedConnection = $$"""akka.ravendb { urls = ["{{Url}}"], name = "db" }""";
        private const string SameConnection = $"""urls = ["{Url}"], name = "db" """;

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [Theory]
        [InlineData("")]
        [InlineData(SameConnection)]
        public void Plugins_without_a_connection_or_with_the_shared_one_should_use_the_shared_store(string connection)
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(connection, connection, SharedConnection));
            var shared = RavenDbDocumentStore.Get(system).Store;
            var persistence = RavenDbPersistence.Get(system);

            // A journal created from its own config section, as Akka.Persistence and Cluster Sharding do
            var journal = new RavenDbJournalConfiguration(system.Settings.Config.GetConfig(JournalId), system);

            using var journalStore = new RavenDbStore(journal, system);
            using var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration, system);

            Assert.Same(shared, journalStore.Instance);
            Assert.Same(shared, snapshotStore.Instance);
        }

        [Theory]
        [InlineData("""urls = ["http://127.0.0.1:2"], name = "db" """)]
        [InlineData($"""urls = ["{Url}"], name = "other" """)]
        [InlineData($"""urls = ["{Url}"], name = "db", http-version = "1.1" """)]
        public void Plugin_with_another_connection_should_use_its_own_store(string snapshotConnection)
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(SameConnection, snapshotConnection, SharedConnection));

            AssertSnapshotStoreUsesItsOwnStore(system);
        }

        [Fact]
        public void Plugin_with_its_own_conventions_should_use_its_own_store()
        {
            var setup = BootstrapSetup.Create().WithConfig(CreateConfig(SameConnection, SameConnection, SharedConnection))
                .And(new RavenDbSnapshotSetup { ModifyDocumentConventions = conventions => conventions.MaxNumberOfRequestsPerSession = 50 });
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);

            AssertSnapshotStoreUsesItsOwnStore(system);
        }

        [Fact]
        public void Plugin_without_a_connection_should_not_ignore_its_own_conventions()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("", "http-version = \"1.1\"", SharedConnection));

            var e = Assert.Throws<ConfigurationException>(() => new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system));
            Assert.Equal("The http-version, disable-tcp-compression and ModifyDocumentConventions of a RavenDB persistence plugin apply only to its own store: set its urls and name", e.Message);
        }

        [Fact]
        public void Plugins_should_use_their_own_stores_without_a_shared_store()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(SameConnection, SameConnection));
            var persistence = RavenDbPersistence.Get(system);

            using var journalStore = new RavenDbStore(persistence.JournalConfiguration, system);
            using var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration, system);

            Assert.NotSame(journalStore.Instance, snapshotStore.Instance);
            Assert.Equal([Url], journalStore.Instance.Urls);
            Assert.Equal("db", journalStore.Instance.Database);
        }

        [Fact]
        public void Plugin_without_any_connection_should_use_the_default_connection()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("", ""));

            using var journalStore = new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system);

            Assert.Equal(["http://localhost:8080"], journalStore.Instance.Urls);
            Assert.Equal("AkkaStorage", journalStore.Instance.Database);
        }

        [Fact]
        public void Plugin_should_not_dispose_the_shared_store()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("", "", SharedConnection));
            var shared = RavenDbDocumentStore.Get(system).Store;

            new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system).Dispose();

            Assert.False(shared.WasDisposed);
        }

        public static IEnumerable<object[]> UnusableStores()
        {
            yield return [(Action<DocumentStore>)(s => s.Database = null), "The shared RavenDB store must have a database to be used by the persistence plugin"];
            yield return [(Action<DocumentStore>)(s => s.Conventions.LoadBalanceBehavior = LoadBalanceBehavior.None),
                "The shared RavenDB store must use LoadBalanceBehavior.UseSessionContext to be used by the persistence plugin"];
            yield return [(Action<DocumentStore>)(s => s.Conventions.OptimisticConcurrencyMode = OptimisticConcurrencyMode.Writes),
                "The shared RavenDB store must not use optimistic concurrency to be used by the persistence plugin"];
            yield return [(Action<DocumentStore>)(s => s.Conventions.FindCollectionName = type => type == typeof(Journal.Types.Event) ? "MyEvents" : DocumentConventions.DefaultGetCollectionName(type)),
                "The shared RavenDB store must use the default collection name for Event to be used by the persistence plugin"];
        }

        [Theory]
        [MemberData(nameof(UnusableStores))]
        public void Shared_store_that_the_plugin_cannot_use_should_fail_with_a_configuration_exception(Action<DocumentStore> configure, string message)
        {
            using var appStore = new DocumentStore { Urls = [Url], Database = "db" };
            appStore.Conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
            configure(appStore);
            appStore.Initialize();

            var setup = BootstrapSetup.Create().WithConfig(CreateConfig("", "")).And(new RavenDbDocumentStoreSetup(appStore));
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);

            var e = Assert.Throws<ConfigurationException>(() => new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system));
            Assert.Equal(message, e.Message);
        }

        [Fact]
        public async Task Hosting_with_the_shared_connection_should_use_the_shared_store()
        {
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka(nameof(RavenDbPersistenceStoreSpec), builder => builder
                    .WithRavenDbStore([Url], "db")
                    .WithRavenDbPersistence([Url], "db")))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();

                using var snapshotStore = new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system);
                Assert.Same(RavenDbDocumentStore.Get(system).Store, snapshotStore.Instance);
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Fact]
        public async Task Journal_snapshot_store_and_read_journal_should_work_on_the_shared_store()
        {
            var databaseName = $"{nameof(RavenDbPersistenceStoreSpec)}_{Guid.NewGuid():N}";
            try
            {
                var shared = $$"""akka.ravendb { urls = ["{{RavenDbFixture.Urls[0]}}"], name = "{{databaseName}}" }""";
                using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("auto-initialize = on", "auto-initialize = on", shared));

                // Two events and a snapshot between them, then a new incarnation recovers from the snapshot and the event after it
                var notes = system.ActorOf(Props.Create(() => new NotesActor("notes")));
                await notes.Ask<Done>("a", Timeout);
                await notes.Ask<Done>(NotesActor.Snapshot, Timeout);
                await notes.Ask<Done>("b", Timeout);
                await notes.GracefulStop(Timeout);

                var recovered = system.ActorOf(Props.Create(() => new NotesActor("notes")));
                var state = await recovered.Ask<NotesActor.State>(NotesActor.Get, Timeout);
                Assert.Equal(["a", "b"], state.Notes);
                Assert.True(state.RecoveredFromSnapshot);

                var store = RavenDbDocumentStore.Get(system).Store;
                Assert.True(store.GetRequestExecutor().NumberOfServerRequests > 0);

                var readJournal = PersistenceQuery.Get(system).ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);
                Assert.Same(store, readJournal.Store.Instance);
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        private static void AssertSnapshotStoreUsesItsOwnStore(ActorSystem system)
        {
            var shared = RavenDbDocumentStore.Get(system).Store;
            var snapshotStore = new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system);
            var own = snapshotStore.Instance;

            Assert.NotSame(shared, own);

            // The plugin disposes its own store, never the shared store
            snapshotStore.Dispose();
            Assert.True(own.WasDisposed);
            Assert.False(shared.WasDisposed);
        }

        private static Config CreateConfig(string journalSection, string snapshotSection, string shared = "")
        {
            return ConfigurationFactory.ParseString($$"""
                                                      akka.persistence.journal.plugin = "{{JournalId}}"
                                                      akka.persistence.snapshot-store.plugin = "{{SnapshotStoreId}}"
                                                      {{JournalId}} { {{journalSection}} }
                                                      {{SnapshotStoreId}} { {{snapshotSection}} }
                                                      {{shared}}
                                                      """)
                .WithFallback(RavenDbPersistence.DefaultConfiguration());
        }
    }
}

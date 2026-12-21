using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence.Query;
using Akka.Persistence.RavenDb.Hosting;
using Akka.Persistence.RavenDb.Query;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Akka.Persistence.RavenDb.Tests
{
    /// <summary>
    /// The one document store of the actor system (<see cref="RavenDbPersistence.Store"/>) and the plugins that use it.
    /// </summary>
    public class RavenDbPersistenceStoreSpec : IClassFixture<RavenDbFixture>
    {
        private const string JournalId = "akka.persistence.journal.ravendb";
        private const string SnapshotStoreId = "akka.persistence.snapshot-store.ravendb";

        // A DocumentStore connects on its first request, so the tests that never send one need no server
        private const string Url = "http://127.0.0.1:1";
        private const string JournalConnection = $"""urls = ["{Url}"], name = "db" """;

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [Fact]
        public void Plugins_with_the_journal_connection_should_use_the_store_of_the_actor_system()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(JournalConnection, JournalConnection));
            var persistence = RavenDbPersistence.Get(system);

            // A journal created from its own config section, as Akka.Persistence and Cluster Sharding do
            var journal = new RavenDbJournalConfiguration(system.Settings.Config.GetConfig(JournalId), system);

            using var journalStore = new RavenDbStore(journal, system);
            using var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration, system);

            Assert.Same(persistence.Store, journalStore.Instance);
            Assert.Same(persistence.Store, snapshotStore.Instance);
        }

        [Theory]
        [InlineData("""urls = ["http://127.0.0.1:2"], name = "db" """)]
        [InlineData($"""urls = ["{Url}"], name = "other" """)]
        [InlineData($"""urls = ["{Url}"], name = "db", http-version = "1.1" """)]
        public void Plugin_with_another_connection_should_use_its_own_store(string snapshotConnection)
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(JournalConnection, snapshotConnection));

            AssertSnapshotStoreUsesItsOwnStore(system);
        }

        [Fact]
        public void Plugin_with_other_conventions_should_use_its_own_store()
        {
            var setup = BootstrapSetup.Create().WithConfig(CreateConfig(JournalConnection, JournalConnection))
                .And(new RavenDbSnapshotSetup { ModifyDocumentConventions = conventions => conventions.MaxNumberOfRequestsPerSession = 50 });
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);

            AssertSnapshotStoreUsesItsOwnStore(system);
        }

        [Fact]
        public async Task Store_should_be_disposed_when_the_actor_system_terminates()
        {
            var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(JournalConnection, JournalConnection));
            var persistence = RavenDbPersistence.Get(system);
            var store = persistence.Store;

            // A plugin stopping does not dispose it
            new RavenDbStore(persistence.SnapshotConfiguration, system).Dispose();
            Assert.False(store.WasDisposed);

            await system.Terminate();
            Assert.True(store.WasDisposed);
        }

        [Fact]
        public async Task Hosting_with_one_connection_should_use_the_store_of_the_actor_system()
        {
            using var host = new HostBuilder()
                .ConfigureServices(services => services.AddAkka(nameof(RavenDbPersistenceStoreSpec), builder => builder
                    .WithRavenDbPersistence([Url], "db", certificatePath: null,
                        modifyDocumentConventions: conventions => conventions.MaxNumberOfRequestsPerSession = 50)))
                .Build();
            await host.StartAsync();

            try
            {
                var system = host.Services.GetRequiredService<ActorSystem>();
                var persistence = RavenDbPersistence.Get(system);

                using var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration, system);
                Assert.Same(persistence.Store, snapshotStore.Instance);
            }
            finally
            {
                await host.StopAsync();
            }
        }

        [Fact]
        public async Task Journal_snapshot_store_and_read_journal_should_work_on_the_store_of_the_actor_system()
        {
            var databaseName = $"{nameof(RavenDbPersistenceStoreSpec)}_{Guid.NewGuid():N}";
            try
            {
                var connection = $"""urls = ["{RavenDbFixture.Urls[0]}"], name = "{databaseName}", auto-initialize = on""";
                using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(connection, connection));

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

                var persistence = RavenDbPersistence.Get(system);
                Assert.True(persistence.Store.GetRequestExecutor().NumberOfServerRequests > 0);

                var readJournal = PersistenceQuery.Get(system).ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);
                Assert.Same(persistence.Store, readJournal.Store.Instance);
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        private static void AssertSnapshotStoreUsesItsOwnStore(ActorSystem system)
        {
            var persistence = RavenDbPersistence.Get(system);
            var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration, system);
            var own = snapshotStore.Instance;

            Assert.NotSame(persistence.Store, own);

            // The plugin disposes its own store, never the store of the actor system
            snapshotStore.Dispose();
            Assert.True(own.WasDisposed);
            Assert.False(persistence.Store.WasDisposed);
        }

        private static Config CreateConfig(string journalConnection, string snapshotConnection)
        {
            return ConfigurationFactory.ParseString($$"""
                                                      akka.persistence.journal.plugin = "{{JournalId}}"
                                                      akka.persistence.snapshot-store.plugin = "{{SnapshotStoreId}}"
                                                      {{JournalId}} { {{journalConnection}} }
                                                      {{SnapshotStoreId}} { {{snapshotConnection}} }
                                                      """)
                .WithFallback(RavenDbPersistence.DefaultConfiguration());
        }
    }
}

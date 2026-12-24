using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence.Query;
using Akka.Persistence.RavenDb.Hosting;
using Akka.Persistence.RavenDb.Journal;
using Akka.Persistence.RavenDb.Query;
using Akka.Persistence.TCK.Query;
using Akka.RavenDb.Common;
using Akka.RavenDb.Common.Hosting;
using Akka.Streams;
using Akka.Streams.Dsl;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Newtonsoft.Json.Serialization;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Json.Serialization.NewtonsoftJson;
using Raven.Client.ServerWide.Operations;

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
        [InlineData("""urls = ["HTTP://127.0.0.1:1/"], name = "db" """)]
        [InlineData($"""urls = ["{Url}"], name = "other" """)]
        public void Plugins_without_a_connection_or_on_the_shared_server_should_use_the_shared_store(string connection)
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

        [Theory]
        [InlineData("http-version = \"1.1\"")]
        [InlineData("disable-tcp-compression = true")]
        public void Plugin_without_a_connection_should_not_ignore_its_own_conventions(string section)
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("", section, SharedConnection));

            var e = Assert.Throws<ConfigurationException>(() => new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system));
            Assert.Equal("A RavenDB persistence plugin without its own urls and name must not set ModifyDocumentConventions, or an http-version or disable-tcp-compression that differs from the shared store", e.Message);
        }

        [Theory]
        [InlineData("")]
        [InlineData(SameConnection)]
        [InlineData("http-version = \"1.1\", disable-tcp-compression = true")]
        [InlineData($"""{SameConnection}, http-version = "1.1", disable-tcp-compression = true""")]
        public void Plugin_should_use_a_shared_store_with_other_conventions_than_the_defaults(string section)
        {
            var shared = $$"""akka.ravendb { {{SameConnection}}, http-version = "1.1", disable-tcp-compression = true }""";
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(section, section, shared));

            using var journalStore = new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system);

            Assert.Same(RavenDbDocumentStore.Get(system).Store, journalStore.Instance);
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
        public void Plugin_with_its_own_connection_should_use_the_shared_store_without_a_default_database()
        {
            using var appStore = new DocumentStore { Urls = [Url] };
            appStore.Initialize();

            var setup = BootstrapSetup.Create().WithConfig(CreateConfig(SameConnection, SameConnection)).And(new RavenDbDocumentStoreSetup(appStore));
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);
            using var journalStore = new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system);

            Assert.Same(RavenDbDocumentStore.Get(system).Store, journalStore.Instance);
        }

        [Fact]
        public void Plugin_should_not_dispose_the_shared_store()
        {
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig("", "", SharedConnection));
            var shared = RavenDbDocumentStore.Get(system).Store;

            new RavenDbStore(RavenDbPersistence.Get(system).SnapshotConfiguration, system).Dispose();

            Assert.False(shared.WasDisposed);
        }

        [Fact]
        public void Plugin_without_a_connection_should_fail_when_the_shared_store_has_no_database()
        {
            using var appStore = new DocumentStore { Urls = [Url] };
            appStore.Initialize();

            var setup = BootstrapSetup.Create().WithConfig(CreateConfig("", "")).And(new RavenDbDocumentStoreSetup(appStore));
            using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);

            var e = Assert.Throws<ConfigurationException>(() => new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system));
            Assert.Equal("The shared RavenDB store must have a database to be used by the persistence plugin", e.Message);
        }

        [Fact]
        public async Task Events_should_be_found_by_tag_when_the_application_store_changes_the_field_names()
        {
            var databaseName = $"{nameof(RavenDbPersistenceStoreSpec)}_{Guid.NewGuid():N}";
            try
            {
                using var appStore = new DocumentStore { Urls = RavenDbFixture.Urls, Database = databaseName };
                appStore.Conventions.Serialization = new NewtonsoftJsonSerializationConventions
                {
                    CustomizeJsonSerializer = serializer => serializer.ContractResolver = new CamelCasePropertyNamesContractResolver()
                };
                appStore.Initialize();

                // The adapter tags the notes that contain a color
                var journal = $$"""
                                auto-initialize = on
                                event-adapters.color-tagger = "{{typeof(ColorFruitTagger).FullName}}, {{typeof(ColorFruitTagger).Assembly.GetName().Name}}"
                                event-adapter-bindings."System.String" = color-tagger
                                """;
                var config = CreateConfig(journal, "auto-initialize = on", "akka.persistence.query.ravendb.wait-for-non-stale = true");
                var setup = BootstrapSetup.Create().WithConfig(config).And(new RavenDbDocumentStoreSetup(appStore));
                using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), setup);

                await system.ActorOf(Props.Create(() => new NotesActor("notes"))).Ask<Done>("a green apple", Timeout);

                var readJournal = PersistenceQuery.Get(system).ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);
                var events = await readJournal.CurrentEventsByTag("green", Offset.NoOffset()).RunWith(Sink.Seq<EventEnvelope>(), system.Materializer());
                Assert.Equal(["a green apple"], events.Select(e => e.Event));
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Plugins_should_work_through_the_shared_store(bool ownDatabase)
        {
            var sharedDatabase = $"{nameof(RavenDbPersistenceStoreSpec)}_{Guid.NewGuid():N}";
            var databaseName = ownDatabase ? $"{nameof(RavenDbPersistenceStoreSpec)}_{Guid.NewGuid():N}" : sharedDatabase;
            try
            {
                var url = RavenDbFixture.Urls[0];
                var connection = ownDatabase ? $"""urls = ["{url}"], name = "{databaseName}", auto-initialize = on""" : "auto-initialize = on";
                var shared = $$"""akka.ravendb { urls = ["{{url}}"], name = "{{sharedDatabase}}" }""";
                using var system = ActorSystem.Create(nameof(RavenDbPersistenceStoreSpec), CreateConfig(connection, connection, shared));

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
                await recovered.GracefulStop(Timeout);

                var readJournal = PersistenceQuery.Get(system).ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);
                var materializer = system.Materializer();
                var events = await readJournal.CurrentEventsByPersistenceId("notes", 0, long.MaxValue).RunWith(Sink.Seq<EventEnvelope>(), materializer);
                Assert.Equal(["a", "b"], events.Select(e => e.Event));
                var liveEvents = await readJournal.EventsByPersistenceId("notes", 0, long.MaxValue).Take(2).RunWith(Sink.Seq<EventEnvelope>(), materializer);
                Assert.Equal(["a", "b"], liveEvents.Select(e => e.Event));
                var ids = await readJournal.PersistenceIds().Take(1).RunWith(Sink.Seq<string>(), materializer);
                Assert.Equal(["notes"], ids);

                var persistence = Persistence.Instance.Apply(system);
                var health = await persistence.CheckJournalHealthAsync(JournalId, CancellationToken.None);
                Assert.Equal(PersistenceHealthStatus.Healthy, health.Status);
                Assert.Equal($"RavenDB database '{databaseName}' is available", health.Description);

                using var journalStore = new RavenDbStore(RavenDbPersistence.Get(system).JournalConfiguration, system);
                Assert.IsType<Status.Success>(await journalStore.EnsureIndexesCreatedAsync());

                var store = RavenDbDocumentStore.Get(system).Store;
                Assert.Same(store, journalStore.Instance);
                Assert.Same(store, readJournal.Store.Instance);

                var indexes = await store.Maintenance.ForDatabase(databaseName).SendAsync(new GetIndexNamesOperation(0, int.MaxValue));
                Assert.Contains(nameof(EventsByTagAndChangeVector), indexes);
                Assert.Contains(nameof(ActorsByChangeVector), indexes);

                // After deleting the first event and the snapshot, the actor recovers from the second event only
                await persistence.JournalFor(null).Ask<DeleteMessagesSuccess>(replyTo => new DeleteMessagesTo("notes", 1, replyTo), Timeout, CancellationToken.None);
                await persistence.SnapshotStoreFor(null).Ask<DeleteSnapshotsSuccess>(new DeleteSnapshots("notes", SnapshotSelectionCriteria.Latest), Timeout);

                var afterDelete = system.ActorOf(Props.Create(() => new NotesActor("notes")));
                Assert.Equal(new NotesActor.State(["b"], RecoveredFromSnapshot: false), await afterDelete.Ask<NotesActor.State>(NotesActor.Get, Timeout), new StateComparer());

                // Nothing is written to the default database of the shared store when the plugins have their own
                if (ownDatabase)
                    Assert.Null(await store.Maintenance.Server.SendAsync(new GetDatabaseRecordOperation(sharedDatabase)));
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        private sealed class StateComparer : IEqualityComparer<NotesActor.State>
        {
            public bool Equals(NotesActor.State x, NotesActor.State y) => x.Notes.SequenceEqual(y.Notes) && x.RecoveredFromSnapshot == y.RecoveredFromSnapshot;

            public int GetHashCode(NotesActor.State obj) => obj.Notes.Length;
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

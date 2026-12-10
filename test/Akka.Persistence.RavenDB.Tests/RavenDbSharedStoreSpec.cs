using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence.RavenDb.Hosting;
using Akka.Persistence.RavenDb.Journal.Types;
using Akka.RavenDb.Common;
using Akka.RavenDb.Common.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Http;

namespace Akka.Persistence.RavenDb.Tests
{
    /// <summary>
    /// The journal and the snapshot store on a shared store (store-name), against the embedded RavenDB.
    /// </summary>
    public class RavenDbSharedStoreSpec : IClassFixture<RavenDbFixture>
    {
        private const string JournalId = "akka.persistence.journal.ravendb";
        private const string SnapshotStoreId = "akka.persistence.snapshot-store.ravendb";

        // The plugins' own connection points to a closed port, so the tests pass only through the shared store
        private const string ClosedPortUrl = "http://127.0.0.1:1";

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task Journal_and_snapshot_store_should_use_the_shared_store_named_by_store_name()
        {
            var databaseName = NewDatabaseName();
            try
            {
                var stores = $$"""akka.ravendb.stores.events { urls = ["{{RavenDbFixture.Urls[0]}}"], name = "{{databaseName}}" }""";
                using var system = ActorSystem.Create(nameof(RavenDbSharedStoreSpec), CreateConfig("events", stores));

                await AssertEventsAndSnapshotsAreKeptAsync(system);

                // The plugins sent their requests through the registry's store, and the health check names its database
                Assert.True(RavenDbStores.Get(system).GetStore("events").GetRequestExecutor().NumberOfServerRequests > 0);

                using var cts = new CancellationTokenSource(Timeout);
                var health = await Persistence.Instance.Apply(system).CheckJournalHealthAsync(JournalId, cts.Token);
                Assert.True(health.Status == PersistenceHealthStatus.Healthy, $"{health.Status}: {health.Description} {health.Exception}");
                Assert.Equal($"RavenDB database '{databaseName}' is available", health.Description);
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        [Fact]
        public async Task Plugins_should_never_dispose_a_shared_store_of_the_application()
        {
            var databaseName = NewDatabaseName();
            try
            {
                using var store = NewStore(databaseName, LoadBalanceBehavior.UseSessionContext);
                var disposed = false;
                store.AfterDispose += (_, _) => disposed = true;

                var setup = BootstrapSetup.Create().WithConfig(CreateConfig("events"))
                    .And(new RavenDbStoresSetup().AddStore("events", store));
                var system = ActorSystem.Create(nameof(RavenDbSharedStoreSpec), setup);

                await AssertEventsAndSnapshotsAreKeptAsync(system);
                Assert.True(store.GetRequestExecutor().NumberOfServerRequests > 0);

                // Termination stops the journal and the snapshot store, then disposes the registry's own stores
                await system.Terminate();
                Assert.False(disposed);
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        [Fact]
        public async Task Hosting_should_configure_the_plugins_to_use_a_shared_store()
        {
            var databaseName = NewDatabaseName();
            try
            {
                using var host = new HostBuilder()
                    .ConfigureServices(services => services.AddAkka(nameof(RavenDbSharedStoreSpec), builder => builder
                        .WithRavenDbStore("events", RavenDbFixture.Urls, databaseName)
                        .WithRavenDbPersistence(
                            journal =>
                            {
                                journal.StoreName = "events";
                                journal.AutoInitialize = true;
                            },
                            snapshot =>
                            {
                                snapshot.StoreName = "events";
                                snapshot.AutoInitialize = true;
                            })))
                    .Build();
                await host.StartAsync();

                try
                {
                    var system = host.Services.GetRequiredService<ActorSystem>();
                    Assert.Equal("events", RavenDbPersistence.Get(system).JournalConfiguration.StoreName);

                    await AssertEventsAndSnapshotsAreKeptAsync(system);
                    Assert.True(RavenDbStores.Get(system).GetStore("events").GetRequestExecutor().NumberOfServerRequests > 0);
                }
                finally
                {
                    await host.StopAsync();
                }
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        [Fact]
        public void Store_name_should_be_read_and_the_own_certificate_not_loaded()
        {
            // An https connection without a certificate throws when the plugin uses its own connection
            var config = ConfigurationFactory.ParseString($$"""
                                                            {{JournalId}} {
                                                                store-name = "events"
                                                                urls = ["https://localhost:8080"]
                                                            }
                                                            """).WithFallback(RavenDbPersistence.DefaultConfiguration());
            using var system = ActorSystem.Create(nameof(RavenDbSharedStoreSpec));

            var configuration = new RavenDbJournalConfiguration(config.GetConfig(JournalId), system);

            Assert.Equal("events", configuration.StoreName);
            Assert.Null(configuration.Certificate);
        }

        [Fact]
        public void Blank_store_name_should_mean_the_own_connection()
        {
            var config = ConfigurationFactory.ParseString($$"""{{JournalId}}.store-name = " " """)
                .WithFallback(RavenDbPersistence.DefaultConfiguration());
            using var system = ActorSystem.Create(nameof(RavenDbSharedStoreSpec));

            var configuration = new RavenDbJournalConfiguration(config.GetConfig(JournalId), system);

            Assert.Null(configuration.StoreName);
        }

        [Fact]
        public void Store_name_that_is_not_configured_should_throw()
        {
            using var system = ActorSystem.Create(nameof(RavenDbSharedStoreSpec), CreateConfig("missing"));

            var exception = Assert.Throws<ConfigurationException>(() => new RavenDbStore(JournalConfiguration(system), system));

            Assert.Contains("'missing' is not configured", exception.Message);
        }

        [Fact]
        public void Shared_store_without_session_context_load_balancing_should_throw()
        {
            using var store = NewStore("Events", LoadBalanceBehavior.None);
            using var system = CreateSystemWith(store);

            var exception = Assert.Throws<ConfigurationException>(() => new RavenDbStore(JournalConfiguration(system), system));

            Assert.Contains("must use LoadBalanceBehavior.UseSessionContext", exception.Message);
        }

        [Fact]
        public void Shared_store_with_optimistic_concurrency_should_throw()
        {
            using var store = NewStore("Events", LoadBalanceBehavior.UseSessionContext, conventions => conventions.UseOptimisticConcurrency = true);
            using var system = CreateSystemWith(store);

            var exception = Assert.Throws<ConfigurationException>(() => new RavenDbStore(JournalConfiguration(system), system));

            Assert.Contains("must not use optimistic concurrency", exception.Message);
        }

        [Theory]
        [InlineData(typeof(Journal.Types.Event))]
        [InlineData(typeof(EventMetadata))]
        [InlineData(typeof(UniqueActor))]
        [InlineData(typeof(Snapshot.Types.Snapshot))]
        public void Shared_store_with_other_collection_names_should_throw(Type renamed)
        {
            // The document IDs and indexes of the plugin are built from the collection names
            using var store = NewStore("Events", LoadBalanceBehavior.UseSessionContext, conventions => conventions.FindCollectionName = type =>
                type == renamed ? "App" + DocumentConventions.DefaultGetCollectionName(type) : DocumentConventions.DefaultGetCollectionName(type));
            using var system = CreateSystemWith(store);

            var exception = Assert.Throws<ConfigurationException>(() => new RavenDbStore(JournalConfiguration(system), system));

            Assert.Contains($"must use the default collection name for {renamed.Name}", exception.Message);
        }

        [Fact]
        public void Shared_store_without_a_database_should_throw()
        {
            using var store = NewStore(null, LoadBalanceBehavior.UseSessionContext);
            using var system = CreateSystemWith(store);

            var exception = Assert.Throws<ConfigurationException>(() => new RavenDbStore(JournalConfiguration(system), system));

            Assert.Contains("must have a database", exception.Message);
        }

        [Fact]
        public void Constructor_without_actor_system_should_throw_for_a_store_name()
        {
            using var store = NewStore("Events", LoadBalanceBehavior.UseSessionContext);
            using var system = CreateSystemWith(store);

            Assert.Throws<ArgumentNullException>(() => new RavenDbStore(JournalConfiguration(system)));
        }

        // Saves two events and a snapshot between them, then recovers a new incarnation from the snapshot and the event after it
        private static async Task AssertEventsAndSnapshotsAreKeptAsync(ActorSystem system)
        {
            var notes = system.ActorOf(Props.Create(() => new NotesActor("notes")));
            await notes.Ask<Done>("a", Timeout);
            await notes.Ask<Done>(NotesActor.Snapshot, Timeout);
            await notes.Ask<Done>("b", Timeout);
            await notes.GracefulStop(Timeout);

            var recovered = system.ActorOf(Props.Create(() => new NotesActor("notes")));
            var state = await recovered.Ask<NotesActor.State>(NotesActor.Get, Timeout);

            Assert.Equal(["a", "b"], state.Notes);
            Assert.True(state.RecoveredFromSnapshot);
        }

        private static RavenDbJournalConfiguration JournalConfiguration(ActorSystem system)
            => new(system.Settings.Config.GetConfig(JournalId), system);

        private static ActorSystem CreateSystemWith(IDocumentStore store)
            => ActorSystem.Create(nameof(RavenDbSharedStoreSpec), BootstrapSetup.Create().WithConfig(CreateConfig("events"))
                .And(new RavenDbStoresSetup().AddStore("events", store)));

        // A DocumentStore connects on its first request, so a store that is never used needs no server
        private static IDocumentStore NewStore(string databaseName, LoadBalanceBehavior loadBalanceBehavior, Action<DocumentConventions> configure = null)
        {
            var store = new DocumentStore
            {
                Urls = RavenDbFixture.Urls,
                Database = databaseName,
                Conventions = { LoadBalanceBehavior = loadBalanceBehavior }
            };
            configure?.Invoke(store.Conventions);
            return store.Initialize();
        }

        private static string NewDatabaseName() => $"{nameof(RavenDbSharedStoreSpec)}_{Guid.NewGuid():N}";

        private static Config CreateConfig(string storeName, string other = "")
        {
            var pluginConfig = $$"""
                                 store-name = "{{storeName}}"
                                 urls = ["{{ClosedPortUrl}}"]
                                 name = "unreachable"
                                 auto-initialize = on
                                 """;

            return ConfigurationFactory.ParseString($$"""
                                                      akka.persistence.journal.plugin = "{{JournalId}}"
                                                      akka.persistence.snapshot-store.plugin = "{{SnapshotStoreId}}"
                                                      {{JournalId}} { {{pluginConfig}} }
                                                      {{SnapshotStoreId}} { {{pluginConfig}} }
                                                      {{other}}
                                                      """)
                .WithFallback(RavenDbPersistence.DefaultConfiguration());
        }

        private sealed class NotesActor : ReceivePersistentActor
        {
            public const string Snapshot = "snapshot";
            public const string Get = "get";

            public sealed record State(string[] Notes, bool RecoveredFromSnapshot);

            private readonly List<string> _notes = [];
            private bool _recoveredFromSnapshot;
            private IActorRef _snapshotRequester;

            public NotesActor(string persistenceId)
            {
                PersistenceId = persistenceId;

                // The snapshot is one string: the plugin's JSON serializer would return an array as a JArray
                Recover<SnapshotOffer>(offer =>
                {
                    _notes.AddRange(((string)offer.Snapshot).Split(','));
                    _recoveredFromSnapshot = true;
                });
                Recover<string>(note => _notes.Add(note));

                Command<string>(command => command == Get, _ => Sender.Tell(new State(_notes.ToArray(), _recoveredFromSnapshot)));
                Command<string>(command => command == Snapshot, _ =>
                {
                    _snapshotRequester = Sender;
                    SaveSnapshot(string.Join(",", _notes));
                });
                Command<string>(note => Persist(note, persisted =>
                {
                    _notes.Add(persisted);
                    Sender.Tell(Done.Instance);
                }));
                Command<SaveSnapshotSuccess>(_ => _snapshotRequester?.Tell(Done.Instance));
                Command<SaveSnapshotFailure>(failure => _snapshotRequester?.Tell(new Status.Failure(failure.Cause)));
            }

            public override string PersistenceId { get; }
        }
    }
}

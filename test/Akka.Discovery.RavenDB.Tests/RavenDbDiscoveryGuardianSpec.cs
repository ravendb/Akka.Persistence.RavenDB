using Akka.Actor;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.Xunit2;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// The guardian against the embedded RavenDB (and an unreachable server), with short retry delays.
    /// </summary>
    public class RavenDbDiscoveryGuardianSpec : RavenDbTestBase
    {
        private const string Id = "akka/discovery/shop/node-1:8558";

        private const string NodeSettings = """
            service-name = "shop"
            public-hostname = "node-1"
            retry-backoff = 100ms
            max-retry-backoff = 500ms
            operation-timeout = 2s
            """;

        private static readonly TimeSpan AskTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        private static RavenDbDiscoverySettings CreateNodeSettings(IDocumentStore store, string settings = "")
            => CreateSettings(store, NodeSettings + "\n" + settings);

        // Port 1 refuses connections, so every operation fails at once
        private static RavenDbDiscoverySettings UnreachableSettings()
            => RavenDbDiscoverySettings.Create(Akka.Configuration.Config.Empty, ConfigurationFactory.ParseString(NodeSettings + """

                urls = ["http://127.0.0.1:1"]
                name = "Discovery"
                """));

        private static IDocumentStore UnreachableStore()
            => new DocumentStore { Urls = ["http://127.0.0.1:1"], Database = "Discovery" }.Initialize();

        private static Task<IReadOnlyList<DiscoveryMember>> LookupAsync(IActorRef guardian, string service = "shop")
            => guardian.Ask<IReadOnlyList<DiscoveryMember>>(new Lookup(service), AskTimeout);

        private static async Task<bool> ExistsAsync(IDocumentStore store, string id = Id)
        {
            using var session = store.OpenAsyncSession();
            return await session.Advanced.ExistsAsync(id);
        }

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (!await condition())
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Timed out after {WaitTimeout} waiting until {what}");

                await Task.Delay(100);
            }
        }

        // Waits until the guardian has registered this node (a lookup returns it)
        private static Task WaitUntilRegisteredAsync(IActorRef guardian)
            => WaitUntilAsync(async () => (await LookupAsync(guardian)).Any(m => m.Host == "node-1"), "the node is registered");

        private static TestProbe WarningsProbe(ActorSystem system)
        {
            var probe = new TestProbe(system, new XunitAssertions());
            system.EventStream.Subscribe(probe.Ref, typeof(Warning));
            return probe;
        }

        private static ValueTask<Warning> ExpectWarningAsync(TestProbe probe, string startsWith)
            => probe.FishForMessageAsync<Warning>(w => w.Message.ToString()!.StartsWith(startsWith), WaitTimeout);

        private static async Task StoreMemberAsync(IDocumentStore store, string host)
        {
            var now = DateTimeOffset.UtcNow;
            using var session = store.OpenAsyncSession();
            await session.StoreAsync(
                new DiscoveryMember { ServiceName = "shop", Host = host, Port = 8558, Created = now, LastUpdate = now },
                DiscoveryMember.GetId("shop", host, 8558));
            await session.SaveChangesAsync();
        }

        private static Task SetDatabaseDisabledAsync(IDocumentStore store, bool disabled)
            => store.Maintenance.Server.SendAsync(new ToggleDatabasesStateOperation(store.Database, disabled));

        [Fact]
        public async Task Guardian_should_register_this_node_and_return_it_on_lookup()
        {
            using var store = NewDatabase();
            await StoreMemberAsync(store, "node-2");
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store), store));

            await WaitUntilRegisteredAsync(guardian);

            var members = await LookupAsync(guardian);
            Assert.Equal(["node-1", "node-2"], members.Select(m => m.Host).OrderBy(h => h));
            Assert.True(await ExistsAsync(store));
        }

        [Fact]
        public async Task Heartbeat_should_keep_the_registered_document_fresh()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store, "ttl-heartbeat-interval = 500ms"), store));
            await WaitUntilRegisteredAsync(guardian);
            var registered = (await LookupAsync(guardian)).Single().LastUpdate;

            await WaitUntilAsync(async () => (await LookupAsync(guardian)).Single().LastUpdate > registered, "the heartbeat refreshes the document");
        }

        [Fact]
        public async Task Lookup_for_another_service_should_return_an_empty_list()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store), store));
            await WaitUntilRegisteredAsync(guardian);
            var warnings = WarningsProbe(system);

            Assert.Empty(await LookupAsync(guardian, "orders"));
            await ExpectWarningAsync(warnings, "Lookup for service [orders] answered with an empty list");
        }

        [Fact]
        public async Task Lookup_before_registration_should_return_an_empty_list_at_once()
        {
            using var system = ActorSystem.Create("guardian-spec");
            using var unreachable = UnreachableStore();
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(UnreachableSettings(), unreachable));

            Assert.Empty(await LookupAsync(guardian));
        }

        [Fact]
        public async Task Registration_should_be_retried_until_RavenDB_is_available()
        {
            using var store = NewDatabase();
            await SetDatabaseDisabledAsync(store, true);
            using var system = ActorSystem.Create("guardian-spec");
            var warnings = WarningsProbe(system);
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store), store));

            await ExpectWarningAsync(warnings, "Failed to register this node in RavenDB, retrying");
            await ExpectWarningAsync(warnings, "Failed to register this node in RavenDB, retrying");
            await SetDatabaseDisabledAsync(store, false);

            await WaitUntilRegisteredAsync(guardian);
        }

        [Fact]
        public async Task Lookups_that_arrive_while_one_runs_should_get_the_same_result()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store), store));
            await WaitUntilRegisteredAsync(guardian);
            var first = new TestProbe(system, new XunitAssertions());
            var second = new TestProbe(system, new XunitAssertions());

            // The second lookup arrives long before the RavenDB call of the first one returns
            guardian.Tell(new Lookup("shop"), first.Ref);
            guardian.Tell(new Lookup("shop"), second.Ref);

            var firstAnswer = await first.ExpectMsgAsync<IReadOnlyList<DiscoveryMember>>(WaitTimeout);
            var secondAnswer = await second.ExpectMsgAsync<IReadOnlyList<DiscoveryMember>>(WaitTimeout);

            // One RavenDB call, one result object for both callers
            Assert.Same(firstAnswer, secondAnswer);
            Assert.Equal("node-1", Assert.Single(firstAnswer).Host);
        }

        [Fact]
        public async Task Failed_lookup_should_answer_all_waiting_callers_with_an_empty_list_and_not_retry()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store), store));
            await WaitUntilRegisteredAsync(guardian);
            var warnings = WarningsProbe(system);
            var first = new TestProbe(system, new XunitAssertions());
            var second = new TestProbe(system, new XunitAssertions());

            await SetDatabaseDisabledAsync(store, true);
            guardian.Tell(new Lookup("shop"), first.Ref);
            guardian.Tell(new Lookup("shop"), second.Ref);

            Assert.Empty(await first.ExpectMsgAsync<IReadOnlyList<DiscoveryMember>>(WaitTimeout));
            Assert.Empty(await second.ExpectMsgAsync<IReadOnlyList<DiscoveryMember>>(WaitTimeout));
            await ExpectWarningAsync(warnings, "Failed to look up the nodes of service [shop] in RavenDB");

            // The guardian is not stuck: once the database is back, the next lookup reads it again.
            // The test database runs in memory, so disabling it dropped its documents; node-2 is stored after.
            await SetDatabaseDisabledAsync(store, false);
            await StoreMemberAsync(store, "node-2");
            await WaitUntilAsync(async () => (await LookupAsync(guardian)).Any(m => m.Host == "node-2"), "a lookup after the failure reads the database");
        }

        [Fact]
        public async Task Stop_should_remove_this_node_and_stop_the_guardian()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store, "ttl-heartbeat-interval = 500ms"), store));
            await WaitUntilRegisteredAsync(guardian);
            var watcher = new TestProbe(system, new XunitAssertions());
            watcher.Watch(guardian);

            await guardian.Ask<Done>(StopDiscovery.Instance, AskTimeout);

            await watcher.ExpectTerminatedAsync(guardian, WaitTimeout);
            Assert.False(await ExistsAsync(store));

            // No heartbeat writes the document again
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            Assert.False(await ExistsAsync(store));
        }

        [Fact]
        public async Task Stop_before_registration_should_reply_and_stop_the_guardian()
        {
            using var system = ActorSystem.Create("guardian-spec");
            using var unreachable = UnreachableStore();
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(UnreachableSettings(), unreachable));
            var watcher = new TestProbe(system, new XunitAssertions());
            watcher.Watch(guardian);

            await guardian.Ask<Done>(StopDiscovery.Instance, AskTimeout);

            await watcher.ExpectTerminatedAsync(guardian, WaitTimeout);
        }

        [Fact]
        public async Task Read_only_guardian_should_look_up_without_registering_or_removing()
        {
            using var store = NewDatabase();
            await StoreMemberAsync(store, "node-2");
            using var system = ActorSystem.Create("guardian-spec");
            var guardian = system.ActorOf(RavenDbDiscoveryGuardian.Props(CreateNodeSettings(store, "read-only = true"), store));

            // Lookups that arrive before the guardian started are answered with an empty list
            await WaitUntilAsync(async () => (await LookupAsync(guardian)).Count > 0, "a lookup returns the other node");
            var members = await LookupAsync(guardian);
            await guardian.Ask<Done>(StopDiscovery.Instance, AskTimeout);

            Assert.Equal("node-2", Assert.Single(members).Host);
            Assert.False(await ExistsAsync(store));
            Assert.True(await ExistsAsync(store, DiscoveryMember.GetId("shop", "node-2", 8558)));
        }
    }
}

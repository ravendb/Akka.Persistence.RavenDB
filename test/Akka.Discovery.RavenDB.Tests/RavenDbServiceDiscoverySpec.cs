using System.Net;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;
using Akka.RavenDb.Common;
using Newtonsoft.Json.Serialization;
using Raven.Client.Documents;
using Raven.Client.Json.Serialization.NewtonsoftJson;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// The discovery as Akka.NET uses it: loaded through <see cref="Discovery"/> from the configuration.
    /// </summary>
    public class RavenDbServiceDiscoverySpec : RavenDbTestBase
    {
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

        // The discovery section, the shared connection and the defaults (which hold the "class" setting)
        private static ActorSystem CreateSystem(string name, string url, string database, string discovery, string method = "ravendb")
            => ActorSystem.Create(name, DiscoveryConfig(discovery, method).WithFallback(SharedConnection(url, database)));

        private static ActorSystem CreateSystem(string name, IDocumentStore store, string discovery, string method = "ravendb")
            => CreateSystem(name, store.Urls[0], store.Database, discovery, method);

        private static Akka.Configuration.Config DiscoveryConfig(string discovery, string method = "ravendb")
            => ConfigurationFactory.ParseString($$"""
                akka.discovery {
                    method = {{method}}
                    {{method}} {
                        {{discovery}}
                    }
                }
                """).WithFallback(RavenDbDiscoverySettings.DefaultConfiguration);

        private static string NodeSettings(int port, string service = "shop")
            => $"""
                service-name = "{service}"
                public-hostname = "127.0.0.1"
                public-port = {port}
                """;

        private static async Task WaitUntilAsync(Func<Task<bool>> condition, string what)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (!await condition())
            {
                if (DateTime.UtcNow > deadline)
                    throw new TimeoutException($"Timed out after {WaitTimeout} waiting until {what}");

                await Task.Delay(200);
            }
        }

        private static async Task<IReadOnlyList<int>> LookupPortsAsync(ServiceDiscovery discovery, string service = "shop")
        {
            var resolved = await discovery.Lookup(new Lookup(service), WaitTimeout);
            return resolved.Addresses.Select(a => a.Port ?? 0).OrderBy(p => p).ToList();
        }

        // A node with a short heartbeat, so the tests see several writes
        private static string FastNodeSettings(int port)
            => NodeSettings(port) + """

                ttl = 5s
                ttl-heartbeat-interval = 200ms
                operation-timeout = 2s
                """;

        // The ExpiresAt of the node's document, or null when the document does not exist
        private static async Task<DateTime?> GetExpiresAtAsync(IDocumentStore store)
        {
            using var session = store.OpenAsyncSession();
            var member = await session.LoadAsync<DiscoveryMember>(DiscoveryMember.GetId("shop", "127.0.0.1", 1));
            return member?.ExpiresAt;
        }

        [Fact]
        public async Task Lookup_should_find_the_node_when_the_application_store_changes_the_field_names()
        {
            using var database = NewDatabase();
            using var appStore = new DocumentStore { Urls = database.Urls, Database = database.Database };
            appStore.Conventions.Serialization = new NewtonsoftJsonSerializationConventions
            {
                CustomizeJsonSerializer = serializer => serializer.ContractResolver = new CamelCasePropertyNamesContractResolver()
            };
            appStore.Initialize();
            var setup = BootstrapSetup.Create().WithConfig(DiscoveryConfig(NodeSettings(1))).And(new RavenDbDocumentStoreSetup(appStore));
            using var system = ActorSystem.Create("app-store-spec", setup);

            var discovery = Discovery.Get(system).LoadServiceDiscovery("ravendb");

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([1]), "the node finds itself");
        }

        [Fact]
        public async Task Heartbeat_should_move_the_expiration_forward()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-spec", store, FastNodeSettings(1));
            Discovery.Get(system).LoadServiceDiscovery("ravendb");
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store) is not null, "the node is registered");
            var first = await GetExpiresAtAsync(store);

            await WaitUntilAsync(async () => await GetExpiresAtAsync(store) > first, "the heartbeat writes the document again");
        }

        [Fact]
        public async Task Heartbeat_should_write_a_deleted_document_again()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-deleted-spec", store, FastNodeSettings(1));
            Discovery.Get(system).LoadServiceDiscovery("ravendb");
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store) is not null, "the node is registered");

            using (var session = store.OpenAsyncSession())
            {
                session.Delete(DiscoveryMember.GetId("shop", "127.0.0.1", 1));
                await session.SaveChangesAsync();
            }

            await WaitUntilAsync(async () => await GetExpiresAtAsync(store) is not null, "the heartbeat writes the document again");
        }

        [Fact]
        public async Task Heartbeat_should_keep_going_after_failed_writes()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-failure-spec", store, FastNodeSettings(1));
            var api = ControlledApi(store, system);
            api.FailNextPuts(3);
            CreateDiscovery(system, api);

            // The first three writes fail, so the document can only come from a later heartbeat
            await api.PutsFailed.WaitAsync(WaitTimeout);
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store) is not null, "the heartbeat writes the document after the failures");
        }

        // Creates the discovery of the default section the way Akka.NET does, but on the given api
        private static RavenDbServiceDiscovery CreateDiscovery(ActorSystem system, IRavenDbDiscoveryApi api)
            => new((ExtendedActorSystem)system, system.Settings.Config.GetConfig(RavenDbDiscoverySettings.ConfigPath), api);

        private static ControlledDiscoveryApi ControlledApi(IDocumentStore store, ActorSystem system)
            => new(new RavenDbDiscoveryApi(store, RavenDbDiscoverySettings.Create(system.Settings.Config)));

        [Fact]
        public async Task Shutdown_should_delete_the_document_only_after_the_write_in_flight()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("write-in-flight-node", store, NodeSettings(1));
            var api = ControlledApi(store, system);
            api.HoldNextPut();
            CreateDiscovery(system, api);
            await api.PutStarted.WaitAsync(WaitTimeout);

            // The node leaves while its first write is in flight. The delete must wait for that write:
            // sent before it, the write would bring the document back after the delete
            var terminated = system.Terminate();
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            api.ReleasePut();
            await terminated.WaitAsync(WaitTimeout);
            await api.PutFinished.WaitAsync(WaitTimeout);

            Assert.Null(await GetExpiresAtAsync(store));
        }

        [Fact]
        public void Default_method_should_load_RavenDbServiceDiscovery_without_connecting()
        {
            // Nothing listens on port 1: creating the discovery must not connect
            using var system = CreateSystem("load-spec", "http://127.0.0.1:1", "Discovery", "");

            Assert.IsType<RavenDbServiceDiscovery>(Discovery.Get(system).Default);
        }

        [Fact]
        public void Invalid_settings_should_fail_with_a_configuration_exception()
        {
            using var system = CreateSystem("invalid-spec", "http://127.0.0.1:1", "Discovery", "public-port = 0");

            var exception = Assert.ThrowsAny<Exception>(() => Discovery.Get(system).LoadServiceDiscovery("ravendb"));

            var cause = Assert.IsType<ConfigurationException>(exception.GetBaseException());
            Assert.Contains("'public-port'", cause.Message);
        }

        [Fact]
        public async Task Lookup_should_throw_while_the_server_is_unreachable()
        {
            using var system = CreateSystem("unreachable-spec", "http://127.0.0.1:1", "Discovery", """service-name = "shop" """);
            var discovery = Discovery.Get(system).Default;

            var exception = await Assert.ThrowsAsync<AggregateException>(() => discovery.Lookup(new Lookup("shop"), WaitTimeout));

            Assert.Contains("Failed to retrieve database topology", exception.Message);
        }

        [Fact]
        public async Task Lookup_should_resolve_the_host_port_and_IP_address_of_a_registered_node()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("resolve-spec", store, NodeSettings(18558));
            var discovery = Discovery.Get(system).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).Count == 1, "the node is registered");

            var target = Assert.Single((await discovery.Lookup(new Lookup("shop"), WaitTimeout)).Addresses);
            Assert.Equal("127.0.0.1", target.Host);
            Assert.Equal(18558, target.Port);
            Assert.Equal(IPAddress.Loopback, target.Address);
        }

        [Fact]
        public async Task Custom_method_should_read_its_own_section()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("custom-method-spec", store, $"""
                class = "Akka.Discovery.RavenDb.RavenDbServiceDiscovery, Akka.Discovery.RavenDb"
                {NodeSettings(18558, service: "orders")}
                """, method: "my-ravendb");
            var discovery = Discovery.Get(system).LoadServiceDiscovery("my-ravendb");

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery, "orders")).Count == 1, "the node is registered under service 'orders'");
        }

        [Fact]
        public async Task All_nodes_should_discover_each_other()
        {
            using var store = NewDatabase();
            var systems = new List<ActorSystem>();
            try
            {
                for (var port = 1; port <= 3; port++)
                    systems.Add(CreateSystem($"node-{port}", store, NodeSettings(port)));

                var discoveries = systems.Select(s => Discovery.Get(s).Default).ToList();

                foreach (var discovery in discoveries)
                {
                    await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([1, 2, 3]),
                        "every node finds all three nodes");
                }
            }
            finally
            {
                foreach (var system in systems)
                    system.Dispose();
            }
        }

        [Fact]
        public async Task Shutdown_should_remove_the_document_of_the_node_at_once()
        {
            using var store = NewDatabase();
            using var leaving = CreateSystem("leaving-node", store, NodeSettings(1));
            using var staying = CreateSystem("staying-node", store, NodeSettings(2));
            var discovery = Discovery.Get(staying).Default;
            Discovery.Get(leaving).LoadServiceDiscovery("ravendb");
            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([1, 2]), "both nodes are registered");

            // Terminate runs CoordinatedShutdown, whose cluster-exiting phase removes the document
            await leaving.Terminate();

            using (var session = store.OpenAsyncSession())
                Assert.False(await session.Advanced.ExistsAsync(DiscoveryMember.GetId("shop", "127.0.0.1", 1)));

            Assert.Equal([2], await LookupPortsAsync(discovery));
        }

        [Fact]
        public void Discovery_should_not_be_created_without_a_shared_store()
        {
            using var system = ActorSystem.Create("no-connection-spec", DiscoveryConfig("""service-name = "shop" """));

            var exception = Assert.ThrowsAny<Exception>(() => Discovery.Get(system).LoadServiceDiscovery("ravendb"));

            var cause = Assert.IsType<ConfigurationException>(exception.GetBaseException());
            Assert.Equal("RavenDB has no shared document store: configure 'akka.ravendb' or pass the store in RavenDbDocumentStoreSetup", cause.Message);
        }

        [Fact]
        public async Task Discovery_should_use_the_shared_store()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("shared-store-spec", store, NodeSettings(18558));
            var sharedStore = RavenDbDocumentStore.Get(system).Store;

            var queries = 0;
            sharedStore.GetRequestExecutor().OnBeforeRequest += (_, request) =>
            {
                if (request.Url.Contains("/queries"))
                    Interlocked.Increment(ref queries);
            };

            await LookupPortsAsync(Discovery.Get(system).Default);

            Assert.True(Volatile.Read(ref queries) > 0);
        }
    }
}

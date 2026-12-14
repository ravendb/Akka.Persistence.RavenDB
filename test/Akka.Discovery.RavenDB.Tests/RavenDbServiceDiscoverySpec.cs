using System.Net;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;
using Akka.RavenDb.Common;
using Raven.Client;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// The discovery as Akka.NET uses it: loaded through <see cref="Discovery"/> from the configuration.
    /// </summary>
    public class RavenDbServiceDiscoverySpec : RavenDbTestBase
    {
        private static readonly TimeSpan ResolveTimeout = TimeSpan.FromSeconds(3);
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(15);

        // The discovery section plus the defaults (which hold the "class" setting)
        private static ActorSystem CreateSystem(string name, string discovery, string method = "ravendb", string extraConfig = "")
            => ActorSystem.Create(name, ConfigurationFactory.ParseString($$"""
                {{extraConfig}}
                akka.discovery {
                    method = {{method}}
                    {{method}} {
                        {{discovery}}
                    }
                }
                """).WithFallback(RavenDbDiscoverySettings.DefaultConfiguration));

        private static string NodeSettings(IDocumentStore store, int port, string service = "shop")
            => $"""
                urls = ["{store.Urls[0]}"]
                name = "{store.Database}"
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
            var resolved = await discovery.Lookup(new Lookup(service), ResolveTimeout);
            return resolved.Addresses.Select(a => a.Port ?? 0).OrderBy(p => p).ToList();
        }

        // A node with a short heartbeat, so the tests see several writes
        private static string FastNodeSettings(IDocumentStore store, int port)
            => NodeSettings(store, port) + """

                ttl = 5s
                ttl-heartbeat-interval = 200ms
                operation-timeout = 2s
                """;

        // The @expires of the node's document, or null when the document does not exist
        private static async Task<DateTime?> GetExpiresAtAsync(IDocumentStore store, int port)
        {
            using var session = store.OpenAsyncSession();
            var member = await session.LoadAsync<DiscoveryMember>(DiscoveryMember.GetId("shop", "127.0.0.1", port));
            if (member is null)
                return null;

            return DateTimeOffset.Parse((string)session.Advanced.GetMetadataFor(member)[Constants.Documents.Metadata.Expires]).UtcDateTime;
        }

        [Fact]
        public async Task Heartbeat_should_move_the_expiration_forward()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-spec", FastNodeSettings(store, 1));
            Discovery.Get(system).LoadServiceDiscovery("ravendb");
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store, 1) is not null, "the node is registered");
            var first = await GetExpiresAtAsync(store, 1);

            await WaitUntilAsync(async () => await GetExpiresAtAsync(store, 1) > first, "the heartbeat writes the document again");
        }

        [Fact]
        public async Task Heartbeat_should_write_a_deleted_document_again()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-deleted-spec", FastNodeSettings(store, 1));
            Discovery.Get(system).LoadServiceDiscovery("ravendb");
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store, 1) is not null, "the node is registered");

            using (var session = store.OpenAsyncSession())
            {
                session.Delete(DiscoveryMember.GetId("shop", "127.0.0.1", 1));
                await session.SaveChangesAsync();
            }

            await WaitUntilAsync(async () => await GetExpiresAtAsync(store, 1) is not null, "the heartbeat writes the document again");
        }

        [Fact]
        public async Task Heartbeat_should_keep_going_after_failed_writes()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("heartbeat-failure-spec", FastNodeSettings(store, 1));
            var api = ControlledApi(store, system);
            api.FailNextPuts(3);
            CreateDiscovery(system, api);

            // The first three writes fail, so the document can only come from a later heartbeat
            await api.PutsFailed.WaitAsync(WaitTimeout);
            await WaitUntilAsync(async () => await GetExpiresAtAsync(store, 1) is not null, "the heartbeat writes the document after the failures");
        }

        [Fact]
        public async Task Read_only_node_should_find_the_others_without_registering_itself()
        {
            using var store = NewDatabase();
            using var member = CreateSystem("member-node", NodeSettings(store, 1));
            using var client = CreateSystem("read-only-node", NodeSettings(store, 2) + "\nread-only = true");
            Discovery.Get(member).LoadServiceDiscovery("ravendb");
            var discovery = Discovery.Get(client).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([1]), "the read-only node finds the member");

            Assert.Null(await GetExpiresAtAsync(store, 2));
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
            using var system = CreateSystem("write-in-flight-node", NodeSettings(store, 1));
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

            Assert.Null(await GetExpiresAtAsync(store, 1));
        }

        [Fact]
        public async Task Shutdown_should_not_wait_for_a_write_that_never_ends()
        {
            using var store = NewDatabase();

            // A long phase timeout, so only the discovery's own limit can end its shutdown task in time
            using var system = CreateSystem("hanging-write-node", NodeSettings(store, 1),
                extraConfig: "akka.coordinated-shutdown.phases.cluster-exiting.timeout = 60s");
            var api = ControlledApi(store, system);
            api.HangPuts = true;
            CreateDiscovery(system, api);
            await api.PutStarted.WaitAsync(WaitTimeout);

            await system.Terminate().WaitAsync(WaitTimeout);
        }

        [Fact]
        public async Task Lookup_should_return_no_targets_within_the_resolve_timeout_when_RavenDB_does_not_answer()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("hanging-lookup-node", NodeSettings(store, 1) + "\nread-only = true");
            var api = ControlledApi(store, system);
            api.HangLookups = true;
            var discovery = CreateDiscovery(system, api);

            // The call never answers and ignores its token: only the lookup's own limit ends the wait
            var resolved = await discovery.Lookup(new Lookup("shop"), TimeSpan.FromMilliseconds(500)).WaitAsync(WaitTimeout);

            Assert.Equal("shop", resolved.ServiceName);
            Assert.Empty(resolved.Addresses);
        }

        [Fact]
        public void Default_method_should_load_RavenDbServiceDiscovery_without_connecting()
        {
            // Nothing listens on port 1: creating the discovery must not connect
            using var system = CreateSystem("load-spec", """
                urls = ["http://127.0.0.1:1"]
                name = "Discovery"
                """);

            Assert.IsType<RavenDbServiceDiscovery>(Discovery.Get(system).Default);
        }

        [Fact]
        public void Missing_settings_should_fail_with_a_configuration_exception()
        {
            using var system = CreateSystem("invalid-spec", """name = "Discovery" """);

            var exception = Assert.ThrowsAny<Exception>(() => Discovery.Get(system).LoadServiceDiscovery("ravendb"));

            var cause = Assert.IsType<ConfigurationException>(exception.GetBaseException());
            Assert.Contains("'urls'", cause.Message);
        }

        [Fact]
        public async Task Lookup_should_return_no_targets_while_the_server_is_unreachable()
        {
            using var system = CreateSystem("unreachable-spec", """
                urls = ["http://127.0.0.1:1"]
                name = "Discovery"
                service-name = "shop"
                """);
            var discovery = Discovery.Get(system).Default;

            var resolved = await discovery.Lookup(new Lookup("shop"), ResolveTimeout);

            Assert.Equal("shop", resolved.ServiceName);
            Assert.Empty(resolved.Addresses);
        }

        [Fact]
        public async Task Lookup_should_resolve_the_host_port_and_IP_address_of_a_registered_node()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("resolve-spec", NodeSettings(store, 18558));
            var discovery = Discovery.Get(system).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).Count == 1, "the node is registered");

            var target = Assert.Single((await discovery.Lookup(new Lookup("shop"), ResolveTimeout)).Addresses);
            Assert.Equal("127.0.0.1", target.Host);
            Assert.Equal(18558, target.Port);
            Assert.Equal(IPAddress.Loopback, target.Address);
        }

        [Fact]
        public async Task Custom_method_should_read_its_own_section()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("custom-method-spec", $"""
                class = "Akka.Discovery.RavenDb.RavenDbServiceDiscovery, Akka.Discovery.RavenDb"
                {NodeSettings(store, 18558, service: "orders")}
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
                    systems.Add(CreateSystem($"node-{port}", NodeSettings(store, port)));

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
            using var leaving = CreateSystem("leaving-node", NodeSettings(store, 1));
            using var staying = CreateSystem("staying-node", NodeSettings(store, 2));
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
        public void Discovery_without_any_connection_should_fail_with_a_configuration_exception()
        {
            using var system = CreateSystem("no-connection-spec", """service-name = "shop" """);

            var exception = Assert.ThrowsAny<Exception>(() => Discovery.Get(system).LoadServiceDiscovery("ravendb"));

            var cause = Assert.IsType<ConfigurationException>(exception.GetBaseException());
            Assert.Contains("RavenDB discovery has no connection", cause.Message);
        }

        [Fact]
        public async Task Discovery_with_its_own_connection_should_use_the_shared_store_of_that_connection()
        {
            using var store = NewDatabase();
            using var system = CreateSystem("own-connection-spec", NodeSettings(store, 18558));
            var discovery = Discovery.Get(system).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([18558]), "the node is registered");

            // The discovery sent its requests through the registry's store for this connection
            var shared = RavenDbStores.Get(system).GetStore(new RavenDbStoreSettings(store.Urls, store.Database));
            Assert.True(shared.GetRequestExecutor().NumberOfServerRequests > 0);
        }

        [Fact]
        public async Task Discovery_with_a_store_name_should_use_that_store_and_ignore_its_own_connection()
        {
            using var store = NewDatabase();
            using var system = CreateSystemWith("store-name-spec", """
                store-name = "discovery"
                urls = ["http://127.0.0.1:1"]
                name = "unreachable"
                service-name = "shop"
                public-hostname = "127.0.0.1"
                public-port = 18558
                """, other: $$"""akka.ravendb.stores.discovery { urls = ["{{store.Urls[0]}}"], name = "{{store.Database}}" }""");
            var discovery = Discovery.Get(system).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([18558]), "the node is registered");
        }

        [Fact]
        public async Task Discovery_without_a_connection_should_use_the_default_store_and_never_dispose_a_store_of_the_application()
        {
            using var store = NewDatabase();
            var disposed = false;
            store.AfterDispose += (_, _) => disposed = true;
            var system = CreateSystemWith("default-store-spec", """
                service-name = "shop"
                public-hostname = "127.0.0.1"
                public-port = 18558
                """, setup: new RavenDbStoresSetup().AddStore(RavenDbStoreSettings.DefaultStoreName, store));
            var discovery = Discovery.Get(system).Default;

            await WaitUntilAsync(async () => (await LookupPortsAsync(discovery)).SequenceEqual([18558]), "the node is registered");

            await system.Terminate();
            Assert.False(disposed);
        }

        private static ActorSystem CreateSystemWith(string name, string discovery, string other = "", RavenDbStoresSetup? setup = null)
        {
            var config = ConfigurationFactory.ParseString($$"""
                akka.discovery {
                    method = ravendb
                    ravendb {
                        {{discovery}}
                    }
                }
                {{other}}
                """).WithFallback(RavenDbDiscoverySettings.DefaultConfiguration);

            var bootstrap = BootstrapSetup.Create().WithConfig(config);
            return ActorSystem.Create(name, setup is null ? ActorSystemSetup.Create(bootstrap) : bootstrap.And(setup));
        }
    }
}

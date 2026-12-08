using System.Net;
using Akka.Actor;
using Akka.Configuration;
using Akka.Discovery.RavenDb.Types;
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
        private static ActorSystem CreateSystem(string name, string discovery, string method = "ravendb")
            => ActorSystem.Create(name, ConfigurationFactory.ParseString($$"""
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
    }
}

using System.Net;
using System.Net.Sockets;
using Akka.Actor;
using Akka.Cluster;
using Akka.Configuration;
using Akka.Management.Cluster.Bootstrap;
using Akka.Management.Dsl;
using Raven.Client.Documents;
using Xunit.Abstractions;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// End to end: Cluster Bootstrap forms a cluster from nodes that find each other through the RavenDB discovery.
    /// </summary>
    public class ClusterBootstrapSpec : RavenDbTestBase
    {
        private const int NodeCount = 3;
        private static readonly TimeSpan FormTimeout = TimeSpan.FromSeconds(60);

        private readonly ITestOutputHelper _output;

        public ClusterBootstrapSpec(ITestOutputHelper output)
        {
            _output = output;
        }

        private static int GetFreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            try
            {
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                listener.Stop();
            }
        }

        // All nodes run on 127.0.0.1, each with its own Akka.Management port, so Bootstrap must not
        // keep only the contact points on the fallback port (filter-on-fallback-port)
        private static ActorSystem CreateNode(IDocumentStore store, int managementPort)
            => ActorSystem.Create("bootstrap-spec", ConfigurationFactory.ParseString($$"""
                akka {
                    actor.provider = cluster
                    remote.dot-netty.tcp {
                        hostname = "127.0.0.1"
                        port = 0
                    }
                    discovery {
                        method = ravendb
                        ravendb {
                            urls = ["{{store.Urls[0]}}"]
                            name = "{{store.Database}}"
                            service-name = "shop"
                            public-hostname = "127.0.0.1"
                            public-port = {{managementPort}}
                        }
                    }
                    management {
                        http {
                            hostname = "127.0.0.1"
                            port = {{managementPort}}
                        }
                        cluster.bootstrap {
                            contact-point-discovery {
                                service-name = "shop"
                                required-contact-point-nr = {{NodeCount}}
                                stable-margin = 1s
                                interval = 500ms
                            }
                            contact-point {
                                filter-on-fallback-port = false
                                probe-interval = 1s
                            }
                        }
                    }
                }
                """).WithFallback(RavenDbDiscoverySettings.DefaultConfiguration));

        private static int UpMembers(ActorSystem system)
        {
            var count = 0;
            foreach (var member in Cluster.Cluster.Get(system).State.Members)
            {
                if (member.Status == MemberStatus.Up)
                    count++;
            }

            return count;
        }

        [Fact]
        public async Task Nodes_should_form_a_cluster_through_the_RavenDB_discovery()
        {
            using var store = NewDatabase();
            var nodes = new List<ActorSystem>(NodeCount);

            try
            {
                for (var i = 0; i < NodeCount; i++)
                    nodes.Add(CreateNode(store, GetFreePort()));

                foreach (var node in nodes)
                {
                    await AkkaManagement.Get(node).Start();
                    await ClusterBootstrap.Get(node).Start();
                }

                var deadline = DateTime.UtcNow + FormTimeout;
                while (!nodes.TrueForAll(node => UpMembers(node) == NodeCount))
                {
                    if (DateTime.UtcNow > deadline)
                    {
                        foreach (var node in nodes)
                            _output.WriteLine($"{Cluster.Cluster.Get(node).SelfAddress}: {Cluster.Cluster.Get(node).State}");

                        throw new TimeoutException($"The cluster did not form within {FormTimeout}");
                    }

                    await Task.Delay(250);
                }

                // Every node sees the same leader, so they formed one cluster (not several)
                var leader = Cluster.Cluster.Get(nodes[0]).State.Leader;
                Assert.NotNull(leader);
                Assert.All(nodes, node => Assert.Equal(leader, Cluster.Cluster.Get(node).State.Leader));
            }
            finally
            {
                await Task.WhenAll(nodes.Select(node => node.Terminate()));
            }
        }
    }
}

using Akka.Actor;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.TestKit;
using Akka.TestKit.Xunit2;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// End to end: a Cluster Singleton that takes the RavenDB lease (akka.cluster.singleton.use-lease) on a one-node cluster.
    /// </summary>
    public class ClusterSingletonLeaseSpec : RavenDbTestBase
    {
        private const string SystemName = "singleton-spec";
        private const string ManagerName = "singleton";
        private const string OtherOwner = "other-node:2552";
        private const string Started = "started";
        private const string Stopped = "stopped";

        // The lease name ClusterSingletonManager uses: "{system name}-singleton-{manager path}"
        private const string SingletonLeaseName = SystemName + "-singleton-akka://" + SystemName + "/user/" + ManagerName;

        private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(30);

        private static ActorSystem CreateNode(IDocumentStore store)
        {
            var config = ConfigurationFactory.ParseString($$"""
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp {
                    hostname = "127.0.0.1"
                    port = 0
                }
                akka.cluster.singleton {
                    use-lease = "{{RavenDbLeaseSettings.ConfigPath}}"
                    lease-retry-interval = 1s
                }
                # Keep the ActorSystem running after it leaves the cluster, so a test can check the lease afterwards
                akka.coordinated-shutdown {
                    terminate-actor-system = off
                    run-by-actor-system-terminate = off
                }
                akka.coordination.lease.ravendb {
                    urls = ["{{store.Urls[0]}}"]
                    name = "{{store.Database}}"
                    heartbeat-timeout = 30s
                    heartbeat-interval = 1s
                }
                """).WithFallback(RavenDbLease.DefaultConfiguration);

            return ActorSystem.Create(SystemName, config);
        }

        // Joins the node to itself and starts the singleton manager; the singleton reports "started" and "stopped" to the probe
        private static async Task<TestProbe> StartSingletonAsync(ActorSystem system)
        {
            await Cluster.Cluster.Get(system).JoinAsync(Cluster.Cluster.Get(system).SelfAddress);

            var probe = new TestProbe(system, new XunitAssertions());
            system.ActorOf(ClusterSingletonManager.Props(
                Props.Create(() => new ReportingSingleton(probe.Ref)),
                PoisonPill.Instance,
                ClusterSingletonManagerSettings.Create(system)), ManagerName);

            return probe;
        }

        // The lease owner ClusterSingletonManager uses: the node's "system@host:port"
        private static string OwnerOf(ActorSystem system) => Cluster.Cluster.Get(system).SelfAddress.HostPort();

        private static Task<LeaseResource?> ReadLeaseAsync(IDocumentStore store)
            => ReadLeaseAsync(store, SingletonLeaseName);

        [Fact]
        public async Task Singleton_should_start_after_taking_the_lease()
        {
            using var store = NewDatabase();
            using var system = CreateNode(store);

            var probe = await StartSingletonAsync(system);

            probe.ExpectMsg(Started, StartTimeout);
            Assert.Equal(OwnerOf(system), (await ReadLeaseAsync(store))?.Owner);
        }

        [Fact]
        public async Task Singleton_should_not_start_while_another_owner_holds_the_lease()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            Assert.True((await api.WriteAsync(SingletonLeaseName, OtherOwner, 0, ExpiresLater(), CancellationToken.None)).Successful);
            using var system = CreateNode(store);

            var probe = await StartSingletonAsync(system);

            // The manager retries every second; the other owner's lease stays valid for much longer
            probe.ExpectNoMsg(TimeSpan.FromSeconds(3));
            var lease = await ReadLeaseAsync(store);
            Assert.Equal(OtherOwner, lease?.Owner);

            // Once the other owner releases it, the next retry takes the lease and the singleton starts
            Assert.True((await api.DeleteAsync(SingletonLeaseName, lease!.Index, CancellationToken.None)).Successful);
            probe.ExpectMsg(Started, StartTimeout);
            Assert.Equal(OwnerOf(system), (await ReadLeaseAsync(store))?.Owner);
        }

        [Fact]
        public async Task Singleton_should_stop_when_another_owner_takes_the_lease_and_start_again_when_it_is_free()
        {
            using var store = NewDatabase();
            using var system = CreateNode(store);
            var probe = await StartSingletonAsync(system);
            probe.ExpectMsg(Started, StartTimeout);

            // Another owner overwrites the lease: the next heartbeat is rejected, the lease is lost and the singleton stops
            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store);
            Assert.True((await api.WriteAsync(SingletonLeaseName, OtherOwner, current!.Index, ExpiresLater(), CancellationToken.None)).Successful);
            probe.ExpectMsg(Stopped, TimeSpan.FromSeconds(15));

            // The manager keeps retrying; once the other owner releases the lease, the singleton starts again
            var taken = await ReadLeaseAsync(store);
            Assert.Equal(OtherOwner, taken?.Owner);
            Assert.True((await api.DeleteAsync(SingletonLeaseName, taken!.Index, CancellationToken.None)).Successful);
            probe.ExpectMsg(Started, StartTimeout);
            Assert.Equal(OwnerOf(system), (await ReadLeaseAsync(store))?.Owner);
        }

        [Fact]
        public async Task Leaving_the_cluster_should_release_the_lease()
        {
            using var store = NewDatabase();
            using var system = CreateNode(store);
            var probe = await StartSingletonAsync(system);
            probe.ExpectMsg(Started, StartTimeout);

            await Cluster.Cluster.Get(system).LeaveAsync();

            probe.ExpectMsg(Stopped, StartTimeout);
            await probe.AwaitAssertAsync(async () => Assert.Null(await ReadLeaseAsync(store)), TimeSpan.FromSeconds(10));
        }

        private sealed class ReportingSingleton : UntypedActor
        {
            private readonly IActorRef _probe;

            public ReportingSingleton(IActorRef probe) => _probe = probe;

            protected override void PreStart() => _probe.Tell(Started);

            protected override void PostStop() => _probe.Tell(Stopped);

            protected override void OnReceive(object message)
            {
            }
        }
    }
}

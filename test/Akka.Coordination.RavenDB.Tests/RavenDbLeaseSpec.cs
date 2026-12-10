using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.RavenDb.Common;
using Raven.Client.Documents;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// The whole lease (lease, actor, RavenDB API) against the embedded RavenDB, created through Akka's <see cref="LeaseProvider"/>.
    /// </summary>
    public class RavenDbLeaseSpec : RavenDbTestBase
    {
        private const string LeaseName = "test-lease";

        private static ActorSystem CreateSystem(string url, string database, string settings = "")
        {
            var config = ConfigurationFactory.ParseString($$"""
                akka.coordination.lease.ravendb {
                    urls = ["{{url}}"]
                    name = "{{database}}"
                    {{settings}}
                }
                """).WithFallback(RavenDbLease.DefaultConfiguration);

            return ActorSystem.Create("lease-spec", config);
        }

        private static ActorSystem CreateSystem(IDocumentStore store, string settings = "")
            => CreateSystem(store.Urls[0], store.Database, settings);

        private static Lease GetLease(ActorSystem system, string owner, string leaseName = LeaseName)
            => LeaseProvider.Get(system).GetLease(leaseName, RavenDbLeaseSettings.ConfigPath, owner);

        [Fact]
        public void Lease_provider_should_create_a_RavenDb_lease_from_the_configuration()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);

            Assert.IsType<RavenDbLease>(GetLease(system, "owner-1"));
        }

        [Fact]
        public void Lease_should_not_be_created_when_the_heartbeat_interval_is_a_third_of_the_timeout_or_more()
        {
            // Akka accepts an interval below half of the timeout, but here the lease would expire between two heartbeats
            using var system = CreateSystem("http://127.0.0.1:1", "leases", "heartbeat-timeout = 120s\nheartbeat-interval = 40s");

            var e = Assert.ThrowsAny<Exception>(() => GetLease(system, "owner-1"));
            Assert.Contains("heartbeat-interval", e.ToString());
        }

        [Fact]
        public async Task Acquire_should_take_a_free_lease()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");

            Assert.True(await lease.Acquire());

            Assert.True(lease.CheckLease());
            var stored = await new RavenDbLeaseApi(store).ReadAsync(LeaseName, CancellationToken.None);
            Assert.Equal("owner-1", stored?.Owner);
        }

        [Fact]
        public async Task Lease_held_by_another_owner_should_not_be_acquired()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var first = GetLease(system, "owner-1");
            var second = GetLease(system, "owner-2");
            Assert.True(await first.Acquire());

            Assert.False(await second.Acquire());

            Assert.False(second.CheckLease());
            Assert.True(first.CheckLease());
        }

        [Fact]
        public async Task Released_lease_should_be_acquired_by_another_owner()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var first = GetLease(system, "owner-1");
            var second = GetLease(system, "owner-2");
            Assert.True(await first.Acquire());

            Assert.True(await first.Release());

            Assert.False(first.CheckLease());
            Assert.True(await second.Acquire());
        }

        [Fact]
        public async Task Release_of_a_lease_that_is_not_acquired_should_succeed()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);

            Assert.True(await GetLease(system, "owner-1").Release());
        }

        [Fact]
        public async Task Concurrent_acquires_should_both_succeed()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");

            var results = await Task.WhenAll(lease.Acquire(), lease.Acquire());

            Assert.All(results, Assert.True);
        }

        [Fact]
        public async Task Lease_lost_callback_should_be_called_when_another_owner_overwrites_the_lease()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store, "heartbeat-interval = 1s");
            var lease = GetLease(system, "owner-1");
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));

            var api = new RavenDbLeaseApi(store);
            var current = await api.ReadAsync(LeaseName, CancellationToken.None);
            Assert.True((await api.WriteAsync(LeaseName, "owner-2", current!.Index, CancellationToken.None)).Successful);

            // The next heartbeat finds the other owner
            var completed = await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(lost.Task, completed);
            Assert.Null(await lost.Task);
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Acquire_should_fail_when_the_database_does_not_exist()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store.Urls[0], $"missing-{Guid.NewGuid():N}");

            await Assert.ThrowsAnyAsync<LeaseException>(() => GetLease(system, "owner-1").Acquire());
        }

        [Fact]
        public async Task Acquire_should_fail_when_RavenDB_is_unreachable()
        {
            using var system = CreateSystem("http://127.0.0.1:1", "leases", "lease-operation-timeout = 3s");

            await Assert.ThrowsAnyAsync<LeaseException>(() => GetLease(system, "owner-1").Acquire());
        }

        [Fact]
        public async Task Lease_with_its_own_connection_should_use_the_shared_store_of_that_connection()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);

            Assert.True(await GetLease(system, "owner-1").Acquire());

            // The lease sent its requests through the registry's store for this connection
            var shared = RavenDbStores.Get(system).GetStore(new RavenDbStoreSettings(store.Urls, store.Database));
            Assert.True(shared.GetRequestExecutor().NumberOfServerRequests > 0);
        }

        [Fact]
        public async Task Lease_with_a_store_name_should_use_that_store_and_ignore_its_own_connection()
        {
            using var store = NewDatabase();
            using var system = CreateSystemWith(
                lease: """
                       store-name = "leases"
                       urls = ["http://127.0.0.1:1"]
                       name = "unreachable"
                       """,
                other: $$"""akka.ravendb.stores.leases { urls = ["{{store.Urls[0]}}"], name = "{{store.Database}}" }""");

            Assert.True(await GetLease(system, "owner-1").Acquire());
        }

        [Fact]
        public async Task Lease_without_a_connection_should_use_the_default_store_and_never_dispose_a_store_of_the_application()
        {
            using var store = NewDatabase();
            var disposed = false;
            store.AfterDispose += (_, _) => disposed = true;
            var system = CreateSystemWith(lease: "", setup: new RavenDbStoresSetup().AddStore(RavenDbStoreSettings.DefaultStoreName, store));

            Assert.True(await GetLease(system, "owner-1").Acquire());

            await system.Terminate();
            Assert.False(disposed);
        }

        [Fact]
        public void Lease_without_any_connection_should_not_be_created()
        {
            using var system = CreateSystemWith(lease: "");

            var e = Assert.ThrowsAny<Exception>(() => GetLease(system, "owner-1"));
            Assert.Contains("RavenDB lease has no connection", e.ToString());
        }

        private static ActorSystem CreateSystemWith(string lease, string other = "", RavenDbStoresSetup? setup = null)
        {
            var config = ConfigurationFactory.ParseString($$"""
                akka.coordination.lease.ravendb {
                    {{lease}}
                }
                {{other}}
                """).WithFallback(RavenDbLease.DefaultConfiguration);

            var bootstrap = BootstrapSetup.Create().WithConfig(config);
            return ActorSystem.Create("lease-spec", setup is null ? ActorSystemSetup.Create(bootstrap) : bootstrap.And(setup));
        }
    }
}

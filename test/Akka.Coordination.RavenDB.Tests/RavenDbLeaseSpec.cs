using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.RavenDb.Common;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;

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
            var stored = await ReadLeaseAsync(store, LeaseName);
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
        public async Task Release_should_delete_the_value()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");
            Assert.True(await lease.Acquire());

            Assert.True(await lease.Release());

            Assert.Null(await ReadLeaseAsync(store, LeaseName));
        }

        [Fact]
        public async Task Release_should_leave_its_value_to_expire_when_the_index_moved()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");
            Assert.True(await lease.Acquire());

            // As if a heartbeat write timed out here but was applied by RavenDB: the actor doesn't know the new index
            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store, LeaseName);
            var moved = await api.WriteAsync(LeaseName, "owner-1", current!.Index, ExpiresLater(), CancellationToken.None);
            Assert.True(moved.Successful);

            Assert.True(await lease.Release());

            // Release deletes only with the index it knows, so the moved value stays until it expires,
            // and this owner no longer claims the lease
            Assert.False(lease.CheckLease());
            var stored = await ReadLeaseAsync(store, LeaseName);
            Assert.Equal("owner-1", stored?.Owner);
            Assert.Equal(moved.Current!.Index, stored!.Index);
        }

        [Fact]
        public async Task Release_should_keep_the_lease_of_another_owner()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");
            Assert.True(await lease.Acquire());

            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store, LeaseName);
            Assert.True((await api.WriteAsync(LeaseName, "owner-2", current!.Index, ExpiresLater(), CancellationToken.None)).Successful);

            Assert.True(await lease.Release());

            Assert.Equal("owner-2", (await ReadLeaseAsync(store, LeaseName))?.Owner);
        }

        [Fact]
        public async Task Release_should_stop_the_heartbeat_without_calling_the_lost_callback()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store, "heartbeat-interval = 500ms");
            var lease = GetLease(system, "owner-1");
            var lost = false;
            Assert.True(await lease.Acquire(_ => Volatile.Write(ref lost, true)));
            var requests = RavenDbStores.Get(system).GetStore(new RavenDbStoreSettings(store.Urls, store.Database)).GetRequestExecutor();

            Assert.True(await lease.Release());
            var afterRelease = requests.NumberOfServerRequests;

            // Several heartbeat intervals: no request is sent anymore
            await Task.Delay(TimeSpan.FromSeconds(2));

            Assert.Equal(afterRelease, requests.NumberOfServerRequests);
            Assert.False(Volatile.Read(ref lost));
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Release_during_acquire_should_release_the_acquired_lease()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");

            // The release starts while the acquire's write is still on its way to RavenDB
            var acquire = lease.Acquire();
            var release = lease.Release();

            Assert.True(await acquire);
            Assert.True(await release);
            Assert.False(lease.CheckLease());
            Assert.Null(await ReadLeaseAsync(store, LeaseName));
        }

        [Fact]
        public async Task Acquire_during_release_should_keep_the_acquired_lease()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var api = new ControlledLeaseApi(new RavenDbLeaseApi(store)) { HoldDeletes = true };
            var lease = CreateLease(system, api);
            Assert.True(await lease.Acquire());

            // The release is about to delete our value when the acquire starts
            var release = lease.Release();
            await api.DeleteStarted;
            var acquire = lease.Acquire();

            // The acquire waits for the release; taking the value back now would let the release delete it
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            Assert.False(acquire.IsCompleted);

            api.OpenDeletes();
            Assert.True(await release);
            Assert.True(await acquire);

            Assert.True(lease.CheckLease());
            Assert.Equal("owner-1", (await ReadLeaseAsync(store, LeaseName))?.Owner);
        }

        [Fact]
        public async Task Release_should_report_any_failure_as_a_lease_exception()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var api = new ControlledLeaseApi(new RavenDbLeaseApi(store));
            var lease = CreateLease(system, api);
            Assert.True(await lease.Acquire());

            api.DeleteError = new InvalidOperationException("The store is disposed");

            var e = await Assert.ThrowsAsync<LeaseException>(() => lease.Release());
            Assert.IsType<InvalidOperationException>(e.InnerException);
            Assert.False(lease.CheckLease());
        }

        // A lease on a controlled API, created like LeaseProvider creates it
        private static RavenDbLease CreateLease(ActorSystem system, IRavenDbLeaseApi api, string owner = "owner-1")
        {
            var config = system.Settings.Config.GetConfig(RavenDbLeaseSettings.ConfigPath);
            return new RavenDbLease(LeaseSettings.Create(config, LeaseName, owner), (ExtendedActorSystem)system, api);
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
        public async Task Acquire_should_take_back_a_lease_left_by_the_same_owner()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);

            // As if this node restarted before its old value expired
            var api = new RavenDbLeaseApi(store);
            var left = await api.WriteAsync(LeaseName, "owner-1", 0, ExpiresLater(), CancellationToken.None);

            var lease = GetLease(system, "owner-1");

            Assert.True(await lease.Acquire());
            Assert.True(lease.CheckLease());
            var stored = await ReadLeaseAsync(store, LeaseName);
            Assert.Equal("owner-1", stored?.Owner);
            Assert.True(stored!.Index > left.Current!.Index, $"Expected a new write after index {left.Current.Index}, got {stored.Index}");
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
            var current = await ReadLeaseAsync(store, LeaseName);
            Assert.True((await api.WriteAsync(LeaseName, "owner-2", current!.Index, ExpiresLater(), CancellationToken.None)).Successful);

            // The next heartbeat finds the other owner
            var completed = await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(lost.Task, completed);
            Assert.Null(await lost.Task);
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Acquire_should_lose_the_lease_when_another_owner_overwrote_it()
        {
            using var store = NewDatabase();
            // Default heartbeat interval: no heartbeat runs before the second Acquire
            using var system = CreateSystem(store);
            var lease = GetLease(system, "owner-1");
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));

            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store, LeaseName);
            Assert.True((await api.WriteAsync(LeaseName, "owner-2", current!.Index, ExpiresLater(), CancellationToken.None)).Successful);

            Assert.False(await lease.Acquire());

            // The callback of the first Acquire ran before the answer, with null: another owner has the lease
            Assert.True(lost.Task.IsCompleted);
            Assert.Null(await lost.Task);
            Assert.False(lease.CheckLease());
            Assert.Equal("owner-2", (await ReadLeaseAsync(store, LeaseName))?.Owner);
        }

        [Fact]
        public async Task Heartbeat_should_refresh_the_lease()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store, "heartbeat-interval = 1s");
            var lease = GetLease(system, "owner-1");
            Assert.True(await lease.Acquire());

            var api = new RavenDbLeaseApi(store);
            var acquired = await ReadLeaseAsync(store, LeaseName);

            var refreshed = await WaitForAsync(async () =>
            {
                var current = await ReadLeaseAsync(store, LeaseName);
                return current!.Index > acquired!.Index ? current : null;
            });

            Assert.Equal("owner-1", refreshed.Owner);
            Assert.True(lease.CheckLease());
        }

        [Fact]
        public async Task Heartbeat_should_keep_the_lease_when_its_own_value_has_another_index()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store, "heartbeat-interval = 1s");
            var lease = GetLease(system, "owner-1");
            var lost = false;
            Assert.True(await lease.Acquire(_ => Volatile.Write(ref lost, true)));

            // As if a heartbeat write timed out here but was applied by RavenDB
            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store, LeaseName);
            var moved = await api.WriteAsync(LeaseName, "owner-1", current!.Index, ExpiresLater(), CancellationToken.None);

            var refreshed = await WaitForAsync(async () =>
            {
                var stored = await ReadLeaseAsync(store, LeaseName);
                return stored!.Index > moved.Current!.Index ? stored : null;
            });

            Assert.Equal("owner-1", refreshed.Owner);
            Assert.False(Volatile.Read(ref lost));
            Assert.True(lease.CheckLease());
        }

        [Fact]
        public async Task Lease_lost_callback_should_get_an_error_when_the_lease_is_removed()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store, "heartbeat-interval = 1s");
            var lease = GetLease(system, "owner-1");
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));

            var api = new RavenDbLeaseApi(store);
            var current = await ReadLeaseAsync(store, LeaseName);
            Assert.True((await api.DeleteAsync(LeaseName, current!.Index, CancellationToken.None)).Successful);

            var completed = await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(lost.Task, completed);
            Assert.IsType<LeaseException>(await lost.Task);
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Lease_should_be_lost_when_it_cannot_be_refreshed_in_time()
        {
            using var store = NewDatabase();

            // The holder gives up at most one interval before the value expires, 3s after its last refresh
            using var system = CreateSystem(store, "heartbeat-timeout = 3s\nheartbeat-interval = 500ms");
            var lease = GetLease(system, "owner-1");
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));

            // Every refresh fails from now on
            await store.Maintenance.Server.SendAsync(new ToggleDatabasesStateOperation(store.Database, disable: true));

            var completed = await Task.WhenAny(lost.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(lost.Task, completed);
            Assert.NotNull(await lost.Task);
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Lease_should_be_lost_before_it_expires_when_the_next_heartbeat_would_be_too_late()
        {
            using var store = NewDatabase();

            // Heartbeats at about 0.9s, 1.8s and 2.7s; the value expires at 3s. After the failure at 2.7s the next
            // heartbeat (3.6s) would be too late, so the lease ends then, before the value expires
            using var system = CreateSystem(store, "heartbeat-timeout = 3s\nheartbeat-interval = 900ms");
            var api = new ControlledLeaseApi(new RavenDbLeaseApi(store));
            var lease = CreateLease(system, api);
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

            // The value expires 3s after the write, so no earlier than 3s after this
            var acquiredBefore = DateTime.UtcNow;
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));
            api.WriteError = new InvalidOperationException("RavenDB is unreachable");

            var cause = await lost.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var lostAt = DateTime.UtcNow;

            Assert.IsType<LeaseTimeoutException>(cause);
            Assert.True(lostAt < acquiredBefore + TimeSpan.FromSeconds(3), $"Lost {lostAt - acquiredBefore} after the acquire");
            Assert.False(lease.CheckLease());
        }

        [Fact]
        public async Task Heartbeat_should_not_wait_past_the_deadline_for_a_write_that_hangs()
        {
            using var store = NewDatabase();

            // Without the cap, the hanging write would keep the owner for the whole 30s operation timeout
            using var system = CreateSystem(store, "heartbeat-timeout = 3s\nheartbeat-interval = 900ms\nlease-operation-timeout = 30s");
            var api = new ControlledLeaseApi(new RavenDbLeaseApi(store));
            var lease = CreateLease(system, api);
            var lost = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var acquiredBefore = DateTime.UtcNow;
            Assert.True(await lease.Acquire(cause => lost.TrySetResult(cause)));
            api.HangWrites = true;

            await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var lostAt = DateTime.UtcNow;

            // The first hanging write gets the whole time left, so the lease ends at the deadline (a small delay allowed)
            Assert.True(lostAt < acquiredBefore + TimeSpan.FromSeconds(5), $"Lost {lostAt - acquiredBefore} after the acquire");
            Assert.False(lease.CheckLease());
        }

        private static async Task<T> WaitForAsync<T>(Func<Task<T?>> check) where T : class
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (await check() is { } value)
                    return value;

                await Task.Delay(100);
            }

            throw new TimeoutException("The condition was not met in 10 seconds");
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

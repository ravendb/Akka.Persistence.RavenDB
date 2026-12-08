using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Akka.Actor;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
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
        public void Leases_of_one_connection_should_share_one_document_store()
        {
            using var store = NewDatabase();
            using var system = CreateSystem(store);
            var settings = RavenDbLeaseSettings.Create(system.Settings.Config.GetConfig(RavenDbLeaseSettings.ConfigPath));

            var stores = RavenDbLeaseStores.Get(system);

            Assert.Same(stores.GetStore(settings), stores.GetStore(settings));
        }

        [Fact]
        public void Store_that_failed_to_be_created_should_be_created_again_on_the_next_call()
        {
            var certificatePath = Path.Combine(Path.GetTempPath(), $"lease-{Guid.NewGuid():N}.pfx");
            try
            {
                // Initialize() doesn't connect, so an unreachable HTTPS URL is enough
                using var system = CreateSystem("https://127.0.0.1:1", "leases", $"certificate-path = \"{certificatePath.Replace("\\", "\\\\")}\"");
                var settings = RavenDbLeaseSettings.Create(system.Settings.Config.GetConfig(RavenDbLeaseSettings.ConfigPath));
                var stores = RavenDbLeaseStores.Get(system);

                // The certificate file doesn't exist yet
                Assert.ThrowsAny<Exception>(() => stores.GetStore(settings));

                using (var rsa = RSA.Create(2048))
                {
                    var request = new CertificateRequest("CN=lease-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                    File.WriteAllBytes(certificatePath, certificate.Export(X509ContentType.Pfx));
                }

                Assert.NotNull(stores.GetStore(settings));
            }
            finally
            {
                File.Delete(certificatePath);
            }
        }

        [Fact]
        public async Task Document_stores_should_be_disposed_when_the_actor_system_terminates()
        {
            using var store = NewDatabase();
            var system = CreateSystem(store);
            var settings = RavenDbLeaseSettings.Create(system.Settings.Config.GetConfig(RavenDbLeaseSettings.ConfigPath));
            var disposed = false;
            RavenDbLeaseStores.Get(system).GetStore(settings).AfterDispose += (_, _) => disposed = true;

            await system.Terminate();

            Assert.True(disposed);
        }
    }
}

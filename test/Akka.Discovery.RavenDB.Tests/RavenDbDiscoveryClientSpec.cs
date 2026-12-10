using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Raven.Client;
using Raven.Client.Documents;

namespace Akka.Discovery.RavenDb.Tests
{
    public class RavenDbDiscoveryClientSpec : RavenDbTestBase
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

        private static RavenDbDiscoveryClient CreateClient(IDocumentStore store, string host = "node-1", int port = 8558, string service = "shop")
        {
            var settings = CreateSettings(store, $$"""
                service-name = "{{service}}"
                public-hostname = "{{host}}"
                public-port = {{port}}
                ttl = {{(int)Ttl.TotalSeconds}}s
                """);

            return new RavenDbDiscoveryClient(store, settings, NoLogger.Instance);
        }

        private static async Task<(DiscoveryMember? Member, string? Expires)> LoadAsync(IDocumentStore store, string id)
        {
            using var session = store.OpenAsyncSession();
            var member = await session.LoadAsync<DiscoveryMember>(id);
            if (member is null)
                return (null, null);

            var metadata = session.Advanced.GetMetadataFor(member);
            return (member, metadata.TryGetValue(Constants.Documents.Metadata.Expires, out string expires) ? expires : null);
        }

        private static async Task StoreAsync(IDocumentStore store, DiscoveryMember member)
        {
            using var session = store.OpenAsyncSession();
            await session.StoreAsync(member, DiscoveryMember.GetId(member.ServiceName, member.Host, member.Port));
            await session.SaveChangesAsync();
        }

        private static void AssertExpiresAfterTtl(string? expires, DateTimeOffset before, DateTimeOffset after)
        {
            Assert.NotNull(expires);
            var expiresAt = DateTimeOffset.Parse(expires);
            Assert.InRange(expiresAt, before + Ttl, after + Ttl);
        }

        [Fact]
        public async Task GetOrCreate_should_create_the_document_with_an_expiration()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);

            var before = DateTimeOffset.UtcNow;
            var member = await client.GetOrCreateAsync(CancellationToken.None);
            var after = DateTimeOffset.UtcNow;

            var (stored, expires) = await LoadAsync(store, "akka/discovery/shop/node-1:8558");
            Assert.NotNull(stored);
            Assert.Equal("shop", stored.ServiceName);
            Assert.Equal("node-1", stored.Host);
            Assert.Equal(8558, stored.Port);
            Assert.InRange(stored.Created, before, after);
            Assert.Equal(stored.Created, stored.LastUpdate);
            Assert.Equal(member.LastUpdate, stored.LastUpdate);
            AssertExpiresAfterTtl(expires, before, after);
        }

        [Fact]
        public async Task GetOrCreate_should_keep_the_creation_time_of_an_existing_document()
        {
            using var store = NewDatabase();
            var created = DateTimeOffset.UtcNow.AddHours(-1);
            await StoreAsync(store, new DiscoveryMember { ServiceName = "shop", Host = "node-1", Port = 8558, Created = created, LastUpdate = created });
            var client = CreateClient(store);

            var before = DateTimeOffset.UtcNow;
            await client.GetOrCreateAsync(CancellationToken.None);

            var (stored, expires) = await LoadAsync(store, "akka/discovery/shop/node-1:8558");
            Assert.NotNull(stored);
            Assert.Equal(created, stored.Created);
            Assert.True(stored.LastUpdate >= before);
            AssertExpiresAfterTtl(expires, before, DateTimeOffset.UtcNow);
        }

        [Fact]
        public async Task GetOrCreate_should_return_the_registered_member_without_calling_RavenDB_again()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            var first = await client.GetOrCreateAsync(CancellationToken.None);

            using (var session = store.OpenAsyncSession())
            {
                session.Delete("akka/discovery/shop/node-1:8558");
                await session.SaveChangesAsync();
            }

            var second = await client.GetOrCreateAsync(CancellationToken.None);

            Assert.Same(first, second);
            Assert.Null((await LoadAsync(store, "akka/discovery/shop/node-1:8558")).Member);
        }

        [Fact]
        public async Task Update_should_refresh_the_last_update_and_the_expiration()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            var member = await client.GetOrCreateAsync(CancellationToken.None);
            var created = member.Created;

            await Task.Delay(50);
            var before = DateTimeOffset.UtcNow;
            await client.UpdateAsync(CancellationToken.None);
            var after = DateTimeOffset.UtcNow;

            var (stored, expires) = await LoadAsync(store, "akka/discovery/shop/node-1:8558");
            Assert.NotNull(stored);
            Assert.Equal(created, stored.Created);
            Assert.InRange(stored.LastUpdate, before, after);
            AssertExpiresAfterTtl(expires, before, after);
        }

        [Fact]
        public async Task Update_should_create_a_deleted_document_again()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            var member = await client.GetOrCreateAsync(CancellationToken.None);

            using (var session = store.OpenAsyncSession())
            {
                session.Delete("akka/discovery/shop/node-1:8558");
                await session.SaveChangesAsync();
            }

            await client.UpdateAsync(CancellationToken.None);

            var (stored, expires) = await LoadAsync(store, "akka/discovery/shop/node-1:8558");
            Assert.NotNull(stored);
            Assert.Equal(member.Created, stored.Created);
            Assert.NotNull(expires);
        }

        [Fact]
        public async Task Update_should_work_on_a_store_with_optimistic_concurrency()
        {
            using var database = NewDatabase();

            // A shared application store may enable optimistic concurrency for all its sessions
            using var store = new DocumentStore
            {
                Urls = database.Urls,
                Database = database.Database,
                Conventions = { UseOptimisticConcurrency = true }
            }.Initialize();

            var client = CreateClient(store);
            await client.GetOrCreateAsync(CancellationToken.None);

            var before = DateTimeOffset.UtcNow;
            await client.UpdateAsync(CancellationToken.None);

            var (stored, _) = await LoadAsync(store, "akka/discovery/shop/node-1:8558");
            Assert.NotNull(stored);
            Assert.True(stored.LastUpdate >= before);
        }

        [Fact]
        public async Task Update_and_remove_should_throw_before_the_node_is_registered()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);

            await Assert.ThrowsAsync<InvalidOperationException>(() => client.UpdateAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.RemoveSelfAsync(CancellationToken.None));
        }

        [Fact]
        public async Task Remove_should_wait_for_the_update_in_flight_so_the_document_stays_deleted()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            await client.GetOrCreateAsync(CancellationToken.None);

            var update = client.UpdateAsync(CancellationToken.None);
            await client.RemoveSelfAsync(CancellationToken.None);
            await update;

            Assert.Null((await LoadAsync(store, "akka/discovery/shop/node-1:8558")).Member);
        }

        [Fact]
        public async Task Update_after_remove_should_not_write_the_document()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            await client.GetOrCreateAsync(CancellationToken.None);
            await client.RemoveSelfAsync(CancellationToken.None);

            await client.UpdateAsync(CancellationToken.None);

            Assert.Null((await LoadAsync(store, "akka/discovery/shop/node-1:8558")).Member);
        }

        [Fact]
        public async Task RemoveSelf_should_delete_only_the_own_document()
        {
            using var store = NewDatabase();
            var client = CreateClient(store, port: 1);
            var other = CreateClient(store, port: 2);
            await client.GetOrCreateAsync(CancellationToken.None);
            await other.GetOrCreateAsync(CancellationToken.None);

            await client.RemoveSelfAsync(CancellationToken.None);

            Assert.Null((await LoadAsync(store, "akka/discovery/shop/node-1:1")).Member);
            Assert.NotNull((await LoadAsync(store, "akka/discovery/shop/node-1:2")).Member);
        }

        [Fact]
        public async Task GetAll_should_return_only_the_nodes_of_the_own_service()
        {
            using var store = NewDatabase();
            await CreateClient(store, host: "a").GetOrCreateAsync(CancellationToken.None);
            await CreateClient(store, host: "b").GetOrCreateAsync(CancellationToken.None);
            // Its prefix "akka/discovery/shop2/" starts with "akka/discovery/shop" but must not match
            await CreateClient(store, host: "c", service: "shop2").GetOrCreateAsync(CancellationToken.None);
            await CreateClient(store, host: "d", service: "orders").GetOrCreateAsync(CancellationToken.None);
            // Its IDs start with "akka/discovery/shop/", the prefix of service "shop"
            await CreateClient(store, host: "e", service: "shop/eu").GetOrCreateAsync(CancellationToken.None);

            var members = await CreateClient(store).GetAllAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

            Assert.Equal(["a", "b"], members.Select(m => m.Host).OrderBy(h => h));
            Assert.All(members, m => Assert.Equal("shop", m.ServiceName));
        }

        [Fact]
        public async Task GetAll_should_skip_stale_nodes()
        {
            using var store = NewDatabase();
            var now = DateTimeOffset.UtcNow;
            await StoreAsync(store, new DiscoveryMember { ServiceName = "shop", Host = "fresh", Port = 8558, Created = now, LastUpdate = now.AddSeconds(-10) });
            await StoreAsync(store, new DiscoveryMember { ServiceName = "shop", Host = "stale", Port = 8558, Created = now, LastUpdate = now.AddSeconds(-100) });

            var members = await CreateClient(store).GetAllAsync(TimeSpan.FromSeconds(90), CancellationToken.None);

            var member = Assert.Single(members);
            Assert.Equal("fresh", member.Host);
        }

        [Fact]
        public async Task GetAll_should_return_all_nodes_without_a_page_limit()
        {
            using var store = NewDatabase();
            var now = DateTimeOffset.UtcNow;
            using (var session = store.OpenAsyncSession())
            {
                // More than the default page size of LoadStartingWith (25)
                for (var port = 1; port <= 40; port++)
                {
                    await session.StoreAsync(
                        new DiscoveryMember { ServiceName = "shop", Host = "node", Port = port, Created = now, LastUpdate = now },
                        DiscoveryMember.GetId("shop", "node", port));
                }

                await session.SaveChangesAsync();
            }

            var members = await CreateClient(store).GetAllAsync(TimeSpan.FromMinutes(1), CancellationToken.None);

            Assert.Equal(40, members.Count);
        }

        [Fact]
        public async Task Operations_should_observe_cancellation()
        {
            using var store = NewDatabase();
            var client = CreateClient(store);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetOrCreateAsync(cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetAllAsync(TimeSpan.FromMinutes(1), cancelled.Token));
        }

        [Theory]
        [InlineData("10.0.0.5", "10.0.0.5")]
        [InlineData("::1", "::1")]
        [InlineData("node-1.example.com", null)]
        public void GetAddress_should_parse_only_IP_hosts(string host, string? expected)
        {
            var member = new DiscoveryMember { Host = host };

            Assert.Equal(expected, member.GetAddress()?.ToString());
        }
    }
}

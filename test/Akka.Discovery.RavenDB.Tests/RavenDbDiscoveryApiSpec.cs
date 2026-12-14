using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace Akka.Discovery.RavenDb.Tests
{
    public class RavenDbDiscoveryApiSpec : RavenDbTestBase
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

        private const string Id = "akka/discovery/shop/node-1:8558";

        private static RavenDbDiscoveryApi CreateApi(IDocumentStore store, string host = "node-1", int port = 8558, string service = "shop")
        {
            var settings = CreateSettings(store, $$"""
                service-name = "{{service}}"
                public-hostname = "{{host}}"
                public-port = {{port}}
                ttl = {{(int)Ttl.TotalSeconds}}s
                """);

            return new RavenDbDiscoveryApi(store, settings);
        }

        private static async Task<(DiscoveryMember? Member, DateTime? ExpiresAt)> LoadAsync(IDocumentStore store, string id = Id)
        {
            using var session = store.OpenAsyncSession();
            var member = await session.LoadAsync<DiscoveryMember>(id);
            if (member is null)
                return (null, null);

            var metadata = session.Advanced.GetMetadataFor(member);
            return (member, metadata.TryGetValue(Constants.Documents.Metadata.Expires, out string expires)
                ? DateTimeOffset.Parse(expires).UtcDateTime
                : null);
        }

        // Stores a node document directly, with the given @expires (none when null)
        private static async Task StoreAsync(IDocumentStore store, string host, DateTime? expiresAt, int port = 8558)
        {
            using var session = store.OpenAsyncSession();
            var member = new DiscoveryMember { ServiceName = "shop", Host = host, Port = port };
            await session.StoreAsync(member, DiscoveryMember.GetId("shop", host, port));
            if (expiresAt is not null)
                session.Advanced.GetMetadataFor(member)[Constants.Documents.Metadata.Expires] = expiresAt.Value.ToString("O");
            await session.SaveChangesAsync();
        }

        private static async Task DeleteAsync(IDocumentStore store, string id = Id)
        {
            using var session = store.OpenAsyncSession();
            session.Delete(id);
            await session.SaveChangesAsync();
        }

        [Fact]
        public async Task Put_should_write_the_document_with_an_expiration()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);

            var before = DateTime.UtcNow;
            await client.PutAsync(CancellationToken.None);
            var after = DateTime.UtcNow;

            var (stored, expiresAt) = await LoadAsync(store);
            Assert.NotNull(stored);
            Assert.Equal("shop", stored.ServiceName);
            Assert.Equal("node-1", stored.Host);
            Assert.Equal(8558, stored.Port);
            Assert.NotNull(expiresAt);
            Assert.InRange(expiresAt.Value, before + Ttl, after + Ttl);
        }

        [Fact]
        public async Task Put_should_move_the_expiration_forward()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);
            var (_, first) = await LoadAsync(store);

            await Task.Delay(50);
            await client.PutAsync(CancellationToken.None);

            var (_, second) = await LoadAsync(store);
            Assert.True(second > first, $"Expected {second:O} after {first:O}");
        }

        [Fact]
        public async Task Put_should_create_a_deleted_document_again()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);
            await DeleteAsync(store);

            await client.PutAsync(CancellationToken.None);

            var (stored, expiresAt) = await LoadAsync(store);
            Assert.NotNull(stored);
            Assert.NotNull(expiresAt);
        }

        [Theory]
        [InlineData(OptimisticConcurrencyMode.Writes)]
        [InlineData(OptimisticConcurrencyMode.WritesAndReads)]
        public async Task Put_should_work_on_a_store_with_optimistic_concurrency(OptimisticConcurrencyMode mode)
        {
            using var database = NewDatabase();

            // A shared application store may enable optimistic concurrency for all its sessions
            using var store = new DocumentStore
            {
                Urls = database.Urls,
                Database = database.Database,
                Conventions = { OptimisticConcurrencyMode = mode }
            }.Initialize();

            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);
            var (_, first) = await LoadAsync(store);

            await Task.Delay(50);
            await client.PutAsync(CancellationToken.None);

            var (_, second) = await LoadAsync(store);
            Assert.True(second > first, $"Expected {second:O} after {first:O}");
        }

        [Fact]
        public async Task Delete_should_delete_only_the_own_document()
        {
            using var store = NewDatabase();
            var client = CreateApi(store, port: 1);
            await client.PutAsync(CancellationToken.None);
            await CreateApi(store, port: 2).PutAsync(CancellationToken.None);

            await client.DeleteAsync(CancellationToken.None);

            Assert.Null((await LoadAsync(store, "akka/discovery/shop/node-1:1")).Member);
            Assert.NotNull((await LoadAsync(store, "akka/discovery/shop/node-1:2")).Member);
        }

        [Fact]
        public async Task Delete_should_succeed_when_the_document_does_not_exist()
        {
            using var store = NewDatabase();

            await CreateApi(store).DeleteAsync(CancellationToken.None);

            Assert.Null((await LoadAsync(store)).Member);
        }

        [Fact]
        public async Task GetLive_should_return_only_the_nodes_of_the_requested_service()
        {
            using var store = NewDatabase();
            await CreateApi(store, host: "a").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "b").PutAsync(CancellationToken.None);
            // Its prefix "akka/discovery/shop2/" starts with "akka/discovery/shop" but must not match
            await CreateApi(store, host: "c", service: "shop2").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "d", service: "orders").PutAsync(CancellationToken.None);
            // Its IDs start with "akka/discovery/shop/", the prefix of service "shop"
            await CreateApi(store, host: "e", service: "shop/eu").PutAsync(CancellationToken.None);
            var client = CreateApi(store);

            var shop = await client.GetLiveAsync("shop", CancellationToken.None);
            // A client may look up any service, not only its own
            var orders = await client.GetLiveAsync("orders", CancellationToken.None);

            Assert.Equal(["a", "b"], shop.Select(m => m.Host).OrderBy(h => h));
            Assert.All(shop, m => Assert.Equal("shop", m.ServiceName));
            Assert.Equal("d", Assert.Single(orders).Host);
        }

        [Fact]
        public async Task GetLive_should_skip_expired_nodes_and_nodes_without_an_expiration()
        {
            using var store = NewDatabase();
            var now = DateTime.UtcNow;
            await StoreAsync(store, "live", now.AddSeconds(30));
            // The test database has document expiration disabled, so an expired document stays until it is deleted
            await StoreAsync(store, "expired", now.AddSeconds(-1));
            await StoreAsync(store, "no-expiration", expiresAt: null);

            var members = await CreateApi(store).GetLiveAsync("shop", CancellationToken.None);

            Assert.Equal("live", Assert.Single(members).Host);
        }

        [Fact]
        public async Task GetLive_should_return_all_nodes_without_a_page_limit()
        {
            using var store = NewDatabase();
            // More than the default page size of LoadStartingWith (25)
            for (var port = 1; port <= 40; port++)
                await CreateApi(store, host: "node", port: port).PutAsync(CancellationToken.None);

            var members = await CreateApi(store).GetLiveAsync("shop", CancellationToken.None);

            Assert.Equal(40, members.Count);
        }

        [Fact]
        public async Task Operations_should_observe_cancellation()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.PutAsync(cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetLiveAsync("shop", cancelled.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.DeleteAsync(cancelled.Token));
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

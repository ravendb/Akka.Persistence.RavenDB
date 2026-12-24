using System.Globalization;
using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Session;

namespace Akka.Discovery.RavenDb.Tests
{
    public class RavenDbDiscoveryApiSpec : RavenDbTestBase
    {
        private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(2);

        private const string Id = "akka/discovery/shop/node-1:8558";

        private static RavenDbDiscoveryApi CreateApi(IDocumentStore store, string host = "node-1", int port = 8558, string service = "shop")
        {
            var settings = CreateSettings($$"""
                service-name = "{{service}}"
                public-hostname = "{{host}}"
                public-port = {{port}}
                ttl = {{(int)Ttl.TotalSeconds}}s
                """);

            return new RavenDbDiscoveryApi(store, settings);
        }

        private static async Task<DiscoveryMember?> LoadAsync(IDocumentStore store, string id = Id)
        {
            using var session = store.OpenAsyncSession();
            return await session.LoadAsync<DiscoveryMember>(id);
        }

        // The @expires metadata, by which RavenDB deletes the document
        private static async Task<DateTime> ReadExpiresAsync(IDocumentStore store)
        {
            using var session = store.OpenAsyncSession();
            var member = await session.LoadAsync<DiscoveryMember>(Id);
            var expires = session.Advanced.GetMetadataFor(member).GetString(Constants.Documents.Metadata.Expires);
            return DateTime.Parse(expires, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        }

        // Stores a node document directly, with the given ExpiresAt
        private static async Task StoreAsync(IDocumentStore store, string host, DateTime expiresAt)
        {
            using var session = store.OpenAsyncSession();
            var member = new DiscoveryMember { ServiceName = "shop", Host = host, Port = 8558, ExpiresAt = expiresAt };
            await session.StoreAsync(member, DiscoveryMember.GetId("shop", host, 8558));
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

            var stored = await LoadAsync(store);
            Assert.NotNull(stored);
            Assert.Equal("shop", stored.ServiceName);
            Assert.Equal("node-1", stored.Host);
            Assert.Equal(8558, stored.Port);
            Assert.InRange(stored.ExpiresAt, before + Ttl, after + Ttl);
            Assert.Equal(stored.ExpiresAt, await ReadExpiresAsync(store));
        }

        [Fact]
        public async Task Put_should_move_the_expiration_forward()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);
            var first = await LoadAsync(store);

            await Task.Delay(50);
            await client.PutAsync(CancellationToken.None);

            var second = await LoadAsync(store);
            Assert.True(second!.ExpiresAt > first!.ExpiresAt, $"Expected {second.ExpiresAt:O} after {first.ExpiresAt:O}");
            Assert.Equal(second.ExpiresAt, await ReadExpiresAsync(store));
        }

        [Theory]
        [InlineData(OptimisticConcurrencyMode.Writes)]
        [InlineData(OptimisticConcurrencyMode.WritesAndReads)]
        public async Task Put_should_work_on_a_store_with_optimistic_concurrency(OptimisticConcurrencyMode mode)
        {
            using var database = NewDatabase();
            using var store = new DocumentStore
            {
                Urls = database.Urls,
                Database = database.Database,
                Conventions = { OptimisticConcurrencyMode = mode }
            }.Initialize();

            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);

            // The second put overwrites the document
            await client.PutAsync(CancellationToken.None);

            Assert.NotNull(await LoadAsync(store));
        }

        [Fact]
        public async Task Put_should_create_a_deleted_document_again()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            await client.PutAsync(CancellationToken.None);
            await DeleteAsync(store);

            await client.PutAsync(CancellationToken.None);

            Assert.NotNull(await LoadAsync(store));
        }

        [Fact]
        public async Task Delete_should_delete_only_the_own_document()
        {
            using var store = NewDatabase();
            var client = CreateApi(store, port: 1);
            await client.PutAsync(CancellationToken.None);
            await CreateApi(store, port: 2).PutAsync(CancellationToken.None);

            await client.DeleteAsync(CancellationToken.None);

            Assert.Null(await LoadAsync(store, "akka/discovery/shop/node-1:1"));
            Assert.NotNull(await LoadAsync(store, "akka/discovery/shop/node-1:2"));
        }

        [Fact]
        public async Task Delete_should_succeed_when_the_document_does_not_exist()
        {
            using var store = NewDatabase();

            await CreateApi(store).DeleteAsync(CancellationToken.None);

            Assert.Null(await LoadAsync(store));
        }

        [Fact]
        public async Task GetLive_should_return_only_the_nodes_of_the_requested_service()
        {
            using var store = NewDatabase();
            await CreateApi(store, host: "a").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "b").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "c", service: "shop2").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "d", service: "orders").PutAsync(CancellationToken.None);
            // Service names are case-sensitive
            await CreateApi(store, host: "f", service: "SHOP").PutAsync(CancellationToken.None);
            await CreateApi(store, host: "e", service: "shop/eu").PutAsync(CancellationToken.None);
            var client = CreateApi(store);

            var shop = await client.GetLiveAsync("shop", CancellationToken.None);
            // A client may look up any service, not only its own
            var orders = await client.GetLiveAsync("orders", CancellationToken.None);

            Assert.Equal(["a", "b"], shop.Select(m => m.Host).OrderBy(h => h));
            Assert.All(shop, m => Assert.Equal("shop", m.ServiceName));
            Assert.Equal("d", Assert.Single(orders).Host);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EnableExpiration_should_enable_it_when_disabled_or_not_configured(bool configured)
        {
            using var store = NewDatabase();
            if (configured)
                await store.Maintenance.SendAsync(new ConfigureExpirationOperation(new ExpirationConfiguration { Disabled = true }));

            await CreateApi(store).EnableExpirationAsync(CancellationToken.None);

            Assert.Equal(new ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 36 * 60 * 60 }, await GetExpirationAsync(store));
        }

        [Fact]
        public async Task EnableExpiration_should_keep_an_enabled_configuration()
        {
            using var store = NewDatabase();
            var configuration = new ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 48 * 60 * 60, MaxItemsToProcess = 1000 };
            await store.Maintenance.SendAsync(new ConfigureExpirationOperation(configuration));

            await CreateApi(store).EnableExpirationAsync(CancellationToken.None);

            Assert.Equal(configuration, await GetExpirationAsync(store));
        }

        [Fact]
        public async Task GetLive_should_skip_expired_nodes()
        {
            using var store = NewDatabase();
            var now = DateTime.UtcNow;
            await StoreAsync(store, "live", now.AddSeconds(30));
            await StoreAsync(store, "expired", now.AddSeconds(-1));

            var members = await CreateApi(store).GetLiveAsync("shop", CancellationToken.None);

            Assert.Equal("live", Assert.Single(members).Host);
        }

        [Fact]
        public async Task GetLive_should_wait_until_the_index_has_the_latest_writes()
        {
            using var store = NewDatabase();
            var client = CreateApi(store);
            // The first lookup creates the index
            Assert.Empty(await client.GetLiveAsync("shop", CancellationToken.None));
            await store.Maintenance.SendAsync(new StopIndexingOperation());
            await client.PutAsync(CancellationToken.None);

            var lookup = client.GetLiveAsync("shop", CancellationToken.None);
            Assert.NotSame(lookup, await Task.WhenAny(lookup, Task.Delay(500)));
            await store.Maintenance.SendAsync(new StartIndexingOperation());

            Assert.Equal("node-1", Assert.Single(await lookup).Host);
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

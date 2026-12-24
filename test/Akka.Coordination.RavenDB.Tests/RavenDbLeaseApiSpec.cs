using System.Globalization;
using Akka.Coordination.RavenDb.Api;
using Akka.Coordination.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations.CompareExchange;
using Raven.Client.Exceptions.Database;

namespace Akka.Coordination.RavenDb.Tests
{
    public class RavenDbLeaseApiSpec : RavenDbTestBase
    {
        private const string LeaseName = "test-lease";

        [Fact]
        public async Task Write_should_store_the_owner_with_the_returned_index()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var written = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var lease = await ReadLeaseAsync(store, LeaseName);

            Assert.NotNull(lease);
            Assert.Equal("node-1", lease.Owner);
            Assert.Equal(written.Current!.Index, lease.Index);
        }

        [Fact]
        public async Task Write_with_index_zero_should_create_lease_when_it_does_not_exist()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);

            var result = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            Assert.True(result.Successful);
            Assert.NotNull(result.Current);
            Assert.Equal("node-1", result.Current.Owner);
            Assert.True(result.Current.Index > 0, $"Expected a positive index, got {result.Current.Index}");
        }

        [Fact]
        public async Task Write_with_index_zero_should_fail_when_lease_exists()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var first = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var second = await api.WriteAsync(LeaseName, "node-2", 0, ExpiresLater(), CancellationToken.None);

            Assert.False(second.Successful);
            Assert.NotNull(second.Current);
            Assert.Equal("node-1", second.Current.Owner);
            Assert.Equal(first.Current!.Index, second.Current.Index);
        }

        [Fact]
        public async Task Write_with_current_index_should_update_lease()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var first = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var second = await api.WriteAsync(LeaseName, "node-2", first.Current!.Index, ExpiresLater(), CancellationToken.None);

            Assert.True(second.Successful);
            Assert.NotNull(second.Current);
            Assert.Equal("node-2", second.Current.Owner);
            Assert.True(second.Current.Index > first.Current.Index,
                $"Expected an index greater than {first.Current.Index}, got {second.Current.Index}");
        }

        [Fact]
        public async Task Write_with_old_index_should_fail_and_return_current_lease()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var first = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);
            var second = await api.WriteAsync(LeaseName, "node-2", first.Current!.Index, ExpiresLater(), CancellationToken.None);

            var stale = await api.WriteAsync(LeaseName, "node-3", first.Current.Index, ExpiresLater(), CancellationToken.None);

            Assert.False(stale.Successful);
            Assert.NotNull(stale.Current);
            Assert.Equal("node-2", stale.Current.Owner);
            Assert.Equal(second.Current!.Index, stale.Current.Index);
        }

        [Fact]
        public async Task Write_with_old_index_should_fail_without_current_lease_when_lease_was_deleted()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var first = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);
            Assert.True((await api.DeleteAsync(LeaseName, first.Current!.Index, CancellationToken.None)).Successful);

            var stale = await api.WriteAsync(LeaseName, "node-1", first.Current.Index, ExpiresLater(), CancellationToken.None);

            Assert.False(stale.Successful);
            Assert.Null(stale.Current);
            Assert.Null(await ReadLeaseAsync(store, LeaseName));
        }

        [Fact]
        public async Task Concurrent_writes_with_same_index_should_let_exactly_one_succeed()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var owners = Enumerable.Range(1, 10).Select(i => $"node-{i}").ToArray();

            var results = await Task.WhenAll(owners.Select(owner => api.WriteAsync(LeaseName, owner, 0, ExpiresLater(), CancellationToken.None)));

            var winner = Assert.Single(results, r => r.Successful);
            Assert.All(results.Where(r => r.Successful == false), r =>
            {
                Assert.NotNull(r.Current);
                Assert.Equal(winner.Current!.Owner, r.Current.Owner);
                Assert.Equal(winner.Current.Index, r.Current.Index);
            });

            var lease = await ReadLeaseAsync(store, LeaseName);
            Assert.NotNull(lease);
            Assert.Equal(winner.Current!.Owner, lease.Owner);
        }

        [Fact]
        public async Task Delete_with_wrong_index_should_keep_lease_and_return_it()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var written = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var deleted = await api.DeleteAsync(LeaseName, written.Current!.Index - 1, CancellationToken.None);

            Assert.False(deleted.Successful);
            Assert.Equal("node-1", deleted.Current?.Owner);
            Assert.Equal(written.Current.Index, deleted.Current!.Index);
            var lease = await ReadLeaseAsync(store, LeaseName);
            Assert.NotNull(lease);
            Assert.Equal("node-1", lease.Owner);
            Assert.Equal(written.Current.Index, lease.Index);
        }

        [Fact]
        public async Task Delete_with_current_index_should_remove_lease()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var written = await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var deleted = await api.DeleteAsync(LeaseName, written.Current!.Index, CancellationToken.None);

            Assert.True(deleted.Successful);
            Assert.Null(deleted.Current);
            Assert.Null(await ReadLeaseAsync(store, LeaseName));
        }

        [Fact]
        public async Task Delete_of_a_missing_lease_should_fail_without_current_lease()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);

            var deleted = await api.DeleteAsync(LeaseName, 1, CancellationToken.None);

            Assert.False(deleted.Successful);
            Assert.Null(deleted.Current);
        }

        [Fact]
        public async Task Write_should_store_lease_under_prefixed_key()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);

            await api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None);

            var stored = await store.Operations.SendAsync(new GetCompareExchangeValueOperation<LeaseBody>("akka/lease/" + LeaseName));
            Assert.NotNull(stored);
            Assert.Equal("node-1", stored.Value.Owner);
        }

        [Fact]
        public async Task Write_should_set_the_expiration()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var expires = DateTime.UtcNow.AddMinutes(2);

            await api.WriteAsync(LeaseName, "node-1", 0, expires, CancellationToken.None);

            Assert.Equal(expires, await ReadExpiresAsync(store));
        }

        [Fact]
        public async Task Write_with_current_index_should_move_the_expiration()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            var first = await api.WriteAsync(LeaseName, "node-1", 0, DateTime.UtcNow.AddMinutes(2), CancellationToken.None);
            var later = DateTime.UtcNow.AddMinutes(10);

            await api.WriteAsync(LeaseName, "node-1", first.Current!.Index, later, CancellationToken.None);

            Assert.Equal(later, await ReadExpiresAsync(store));
        }

        // The @expires metadata RavenDB stores with the lease
        private static async Task<DateTime?> ReadExpiresAsync(IDocumentStore store)
        {
            var stored = await store.Operations.SendAsync(new GetCompareExchangeValueOperation<LeaseBody>("akka/lease/" + LeaseName));
            Assert.NotNull(stored);
            return stored.Metadata.TryGetValue(Constants.Documents.Metadata.Expires, out var expires)
                ? DateTime.Parse(expires.ToString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                : null;
        }

        [Fact]
        public async Task Should_throw_lease_exception_when_database_does_not_exist()
        {
            using var store = NewDatabase();
            using var missingDatabase = new DocumentStore { Urls = store.Urls, Database = $"missing-{Guid.NewGuid():N}" }.Initialize();
            var api = new RavenDbLeaseApi(missingDatabase);

            var e = await Assert.ThrowsAsync<LeaseException>(() => api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), CancellationToken.None));

            Assert.Contains(LeaseName, e.Message);
            Assert.IsType<DatabaseDoesNotExistException>(e.InnerException);
        }

        [Fact]
        public async Task Should_throw_lease_timeout_exception_when_cancelled()
        {
            using var store = NewDatabase();
            var api = new RavenDbLeaseApi(store);
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var e = await Assert.ThrowsAsync<LeaseTimeoutException>(() => api.WriteAsync(LeaseName, "node-1", 0, ExpiresLater(), cts.Token));

            Assert.Contains(LeaseName, e.Message);
            Assert.IsAssignableFrom<OperationCanceledException>(e.InnerException);
        }
    }
}

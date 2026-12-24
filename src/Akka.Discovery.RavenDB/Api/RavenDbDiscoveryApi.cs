using Akka.Discovery.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Operations.Expiration;
using Raven.Client.Documents.Session;

namespace Akka.Discovery.RavenDb.Api
{
    /// <summary>
    /// Stores each node as a document with its address and an <c>ExpiresAt</c> that every write moves to now + ttl.
    /// The same time is written to <c>@expires</c>, by which RavenDB deletes the document.
    /// </summary>
    internal sealed class RavenDbDiscoveryApi : IRavenDbDiscoveryApi
    {
        private readonly IDocumentStore _store;
        private readonly TimeSpan _ttl;
        private readonly DiscoveryMember _self;
        private readonly string _id;

        public RavenDbDiscoveryApi(IDocumentStore store, RavenDbDiscoverySettings settings)
        {
            _store = store;
            _ttl = settings.Ttl;
            _self = new DiscoveryMember { ServiceName = settings.ServiceName, Host = settings.HostName, Port = settings.Port };
            _id = DiscoveryMember.GetId(settings.ServiceName, settings.HostName, settings.Port);
        }

        public async Task EnableExpirationAsync(CancellationToken token)
        {
            if (await _store.Maintenance.SendAsync(new IsExpirationEnabledOperation(), token).ConfigureAwait(false))
                return;

            // 36 hours is the shortest frequency that RavenDB accepts without a license
            var configuration = new ExpirationConfiguration { Disabled = false, DeleteFrequencyInSec = 36 * 60 * 60 };
            await _store.Maintenance.SendAsync(new ConfigureExpirationOperation(configuration), token).ConfigureAwait(false);
        }

        public async Task PutAsync(CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();

            // The document is overwritten without being loaded, which fails on an application store with optimistic concurrency
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.None;

            _self.ExpiresAt = DateTime.UtcNow + _ttl;
            await session.StoreAsync(_self, _id, token).ConfigureAwait(false);
            session.Advanced.GetMetadataFor(_self)[Constants.Documents.Metadata.Expires] = _self.ExpiresAt.ToString("O");
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token)
        {
            var now = DateTime.UtcNow;

            using var session = _store.OpenAsyncSession();

            // Without waiting, an index that is behind the writes misses live nodes
            return await session.Query<DiscoveryMember>()
                .Customize(q => q.WaitForNonStaleResults())
                .Where(m => m.ServiceName == serviceName, exact: true)
                .Where(m => m.ExpiresAt > now)
                .ToListAsync(token)
                .ConfigureAwait(false);
        }

        public async Task DeleteAsync(CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();
            session.Delete(_id);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }
    }
}

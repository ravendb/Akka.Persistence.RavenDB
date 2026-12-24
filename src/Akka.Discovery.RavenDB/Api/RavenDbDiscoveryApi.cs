using System.Runtime.CompilerServices;
using Akka.Discovery.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Commands;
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
            var members = new List<DiscoveryMember>();

            using var session = _store.OpenAsyncSession();

            await foreach (var result in StreamServiceAsync(session, serviceName, token).ConfigureAwait(false))
            {
                if (result.Document.ExpiresAt > now)
                    members.Add(result.Document);
            }

            return members;
        }

        public async Task DeleteAsync(CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();
            session.Delete(_id);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        private static async IAsyncEnumerable<StreamResult<DiscoveryMember>> StreamServiceAsync(IAsyncDocumentSession session, string serviceName,
            [EnumeratorCancellation] CancellationToken token)
        {
            // Streaming has no page size limit, unlike LoadStartingWith
            await using var results = await session.Advanced
                .StreamAsync<DiscoveryMember>(startsWith: DiscoveryMember.GetServicePrefix(serviceName), token: token)
                .ConfigureAwait(false);

            while (await results.MoveNextAsync().ConfigureAwait(false))
            {
                // The prefix also matches services whose name continues after a '/' (for example "shop/eu" for "shop")
                if (string.Equals(results.Current.Document.ServiceName, serviceName, StringComparison.Ordinal))
                    yield return results.Current;
            }
        }
    }
}

using System.Globalization;
using Akka.Discovery.RavenDb.Types;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace Akka.Discovery.RavenDb.Api
{
    /// <summary>
    /// Stores each node as a document with its address and an <c>@expires</c> that every write moves to now + ttl.
    /// When document expiration is enabled on the database, RavenDB also deletes the documents of nodes that stopped.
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

        public async Task PutAsync(CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();

            // The document is overwritten without being loaded, which optimistic concurrency (a store-wide convention) would reject
            session.Advanced.OptimisticConcurrencyMode = OptimisticConcurrencyMode.None;

            await session.StoreAsync(_self, _id, token).ConfigureAwait(false);
            session.Advanced.GetMetadataFor(_self)[Constants.Documents.Metadata.Expires] = (DateTime.UtcNow + _ttl).ToString("O");
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token)
        {
            var now = DateTime.UtcNow;
            var members = new List<DiscoveryMember>();

            using var session = _store.OpenAsyncSession();

            // Streaming has no page size limit, unlike LoadStartingWith
            await using var results = await session.Advanced
                .StreamAsync<DiscoveryMember>(startsWith: DiscoveryMember.GetServicePrefix(serviceName), token: token)
                .ConfigureAwait(false);

            while (await results.MoveNextAsync().ConfigureAwait(false))
            {
                var member = results.Current.Document;

                // The prefix also matches services whose name continues after a '/' (for example "shop/eu" for "shop")
                if (string.Equals(member.ServiceName, serviceName, StringComparison.Ordinal) == false)
                    continue;

                if (results.Current.Metadata.TryGetValue(Constants.Documents.Metadata.Expires, out string expires) == false ||
                    DateTime.TryParse(expires, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out var expiresAt) == false ||
                    expiresAt <= now)
                    continue;

                members.Add(member);
            }

            return members;
        }

        public async Task DeleteAsync(CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();
            session.Delete(_id);
            await session.SaveChangesAsync(token).ConfigureAwait(false);
        }
    }
}

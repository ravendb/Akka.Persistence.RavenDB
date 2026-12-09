// Based on ClusterMemberRedisClient from Akka.Discovery.Redis (https://github.com/akkadotnet/Akka.Management),
// licensed under the Apache License 2.0.

using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;

namespace Akka.Discovery.RavenDb
{
    /// <summary>
    /// Reads and writes the discovery documents of a service. Each node keeps its own document alive with heartbeats;
    /// RavenDB document expiration (<c>@expires</c>) removes the documents of nodes that stopped.
    /// The guardian actor registers the node, looks up and removes it; after registration only the heartbeat actor calls
    /// <see cref="UpdateAsync"/>. <see cref="UpdateAsync"/> and <see cref="RemoveSelfAsync"/> are synchronized, so a refresh
    /// never writes the document again after it was removed.
    /// </summary>
    internal sealed class RavenDbDiscoveryClient
    {
        private readonly IDocumentStore _store;
        private readonly RavenDbDiscoverySettings _settings;
        private readonly ILoggingAdapter _log;
        private readonly string _id;
        private readonly string _servicePrefix;
        private DiscoveryMember? _member;

        // Guards _removed and _pendingUpdate, which UpdateAsync and RemoveSelfAsync use from different actors
        private readonly object _updateLock = new();
        private bool _removed;
        private Task _pendingUpdate = Task.CompletedTask;

        public RavenDbDiscoveryClient(IDocumentStore store, RavenDbDiscoverySettings settings, ILoggingAdapter log)
        {
            _store = store;
            _settings = settings;
            _log = log;
            _id = DiscoveryMember.GetId(settings.ServiceName, settings.HostName, settings.Port);
            _servicePrefix = DiscoveryMember.GetServicePrefix(settings.ServiceName);
        }

        /// <summary>
        /// Registers this node: refreshes its document when one exists (keeping <see cref="DiscoveryMember.Created"/>),
        /// otherwise creates it. After the first success, returns the registered member without calling RavenDB.
        /// </summary>
        public async Task<DiscoveryMember> GetOrCreateAsync(CancellationToken token)
        {
            if (_member is not null)
                return _member;

            using var session = _store.OpenAsyncSession();
            var now = DateTimeOffset.UtcNow;

            var member = await session.LoadAsync<DiscoveryMember>(_id, token).ConfigureAwait(false);
            var found = member is not null;
            if (member is null)
            {
                member = new DiscoveryMember
                {
                    ServiceName = _settings.ServiceName,
                    Host = _settings.HostName,
                    Port = _settings.Port,
                    Created = now
                };
                await session.StoreAsync(member, _id, token).ConfigureAwait(false);
            }

            member.LastUpdate = now;
            SetExpiration(session, member, now);
            await session.SaveChangesAsync(token).ConfigureAwait(false);

            _member = member;

            if (_log.IsDebugEnabled)
                _log.Debug(found ? "Refreshed existing discovery document [{0}]: {1}" : "Created discovery document [{0}]: {1}", _id, member);

            return member;
        }

        /// <summary>
        /// Refreshes the last update time and the expiration of this node's document.
        /// Writes the whole document without reading it first, so a document that was deleted by someone else is created again.
        /// Does nothing after <see cref="RemoveSelfAsync"/>.
        /// </summary>
        /// <exception cref="InvalidOperationException">When this node is not registered yet.</exception>
        public Task UpdateAsync(CancellationToken token)
        {
            var member = _member ?? throw NotRegistered("update");

            lock (_updateLock)
            {
                if (_removed)
                    return Task.CompletedTask;

                // Only one actor calls this, so the refresh in flight (if any) has completed
                return _pendingUpdate = UpdateCoreAsync(member, token);
            }
        }

        private async Task UpdateCoreAsync(DiscoveryMember member, CancellationToken token)
        {
            using var session = _store.OpenAsyncSession();

            // The document is overwritten without being loaded, which optimistic concurrency (a store-wide convention) would reject
            session.Advanced.UseOptimisticConcurrency = false;
            var now = DateTimeOffset.UtcNow;

            member.LastUpdate = now;
            await session.StoreAsync(member, _id, token).ConfigureAwait(false);
            SetExpiration(session, member, now);
            await session.SaveChangesAsync(token).ConfigureAwait(false);

            if (_log.IsDebugEnabled)
                _log.Debug("Refreshed discovery document [{0}], last update [{1:O}]", _id, now);
        }

        /// <summary>
        /// Returns the nodes of this service whose last update is not older than <paramref name="staleThreshold"/>,
        /// so nodes that stopped drop out of lookups before RavenDB removes their documents.
        /// </summary>
        public async Task<IReadOnlyList<DiscoveryMember>> GetAllAsync(TimeSpan staleThreshold, CancellationToken token)
        {
            var oldestAllowed = DateTimeOffset.UtcNow - staleThreshold;
            var members = new List<DiscoveryMember>();

            using var session = _store.OpenAsyncSession();

            // Streaming has no page size limit, unlike LoadStartingWith
            await using var results = await session.Advanced
                .StreamAsync<DiscoveryMember>(startsWith: _servicePrefix, token: token)
                .ConfigureAwait(false);

            while (await results.MoveNextAsync().ConfigureAwait(false))
            {
                var member = results.Current.Document;

                // The prefix also matches services whose name continues after a '/' (for example "shop/eu" for "shop")
                if (string.Equals(member.ServiceName, _settings.ServiceName, StringComparison.Ordinal) == false)
                    continue;

                if (member.LastUpdate < oldestAllowed)
                {
                    if (_log.IsDebugEnabled)
                        _log.Debug("Skipping stale discovery document [{0}], last update [{1:O}] is older than [{2:O}]",
                            results.Current.Id, member.LastUpdate, oldestAllowed);
                    continue;
                }

                members.Add(member);
            }

            if (_log.IsDebugEnabled)
                _log.Debug("Found {0} live nodes of service [{1}]", members.Count, _settings.ServiceName);

            return members;
        }

        /// <summary>
        /// Deletes this node's document, after the refresh in flight (if any) completes. Later refreshes do nothing.
        /// </summary>
        /// <exception cref="InvalidOperationException">When this node is not registered yet.</exception>
        public async Task RemoveSelfAsync(CancellationToken token)
        {
            _ = _member ?? throw NotRegistered("remove");

            Task pendingUpdate;
            lock (_updateLock)
            {
                _removed = true;
                pendingUpdate = _pendingUpdate;
            }

            // A refresh in flight would write the document again after the delete
            try
            {
                await pendingUpdate.ConfigureAwait(false);
            }
            catch
            {
                // Its failure is reported to the heartbeat actor
            }

            using var session = _store.OpenAsyncSession();
            session.Delete(_id);
            await session.SaveChangesAsync(token).ConfigureAwait(false);

            if (_log.IsDebugEnabled)
                _log.Debug("Deleted discovery document [{0}]", _id);
        }

        // RavenDB deletes the document after this time when document expiration is enabled on the database
        private void SetExpiration(IAsyncDocumentSession session, DiscoveryMember member, DateTimeOffset now)
            => session.Advanced.GetMetadataFor(member)[Constants.Documents.Metadata.Expires] = (now + _settings.Ttl).UtcDateTime.ToString("O");

        private static InvalidOperationException NotRegistered(string operation)
            => new($"Cannot {operation} the discovery document: this node is not registered yet");
    }
}

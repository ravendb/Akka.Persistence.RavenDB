using Akka.Discovery.RavenDb.Types;

namespace Akka.Discovery.RavenDb.Api
{
    /// <summary>
    /// Reads and writes the discovery documents in RavenDB. A node is live while its document's <c>@expires</c> is in the future.
    /// </summary>
    internal interface IRavenDbDiscoveryApi
    {
        /// <summary>
        /// Writes this node's document with <c>@expires</c> = now + ttl. Registers the node the first time and keeps it
        /// alive afterwards; a document deleted by someone else is created again.
        /// </summary>
        Task PutAsync(CancellationToken token);

        /// <summary>
        /// Returns the nodes of <paramref name="serviceName"/> whose document has not expired yet. Documents that expired
        /// but were not deleted by RavenDB yet (or never will be, when expiration is disabled) are skipped.
        /// </summary>
        Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token);

        /// <summary>
        /// Deletes this node's document, so other nodes stop finding it before it expires.
        /// </summary>
        Task DeleteAsync(CancellationToken token);
    }
}

using Akka.Discovery.RavenDb.Types;

namespace Akka.Discovery.RavenDb.Api
{
    /// <summary>
    /// Reads and writes the discovery documents in RavenDB. A node is live until the <c>ExpiresAt</c> of its document.
    /// </summary>
    internal interface IRavenDbDiscoveryApi
    {
        /// <summary>
        /// Writes this node's document with <c>ExpiresAt</c> and <c>@expires</c> = now + ttl. Registers the node the
        /// first time and keeps it alive afterwards; a document deleted by someone else is created again.
        /// </summary>
        Task PutAsync(CancellationToken token);

        /// <summary>
        /// Returns the nodes of <paramref name="serviceName"/> whose document has not expired.
        /// </summary>
        Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token);

        /// <summary>
        /// Deletes this node's document, so other nodes stop finding it before it expires.
        /// </summary>
        Task DeleteAsync(CancellationToken token);
    }
}

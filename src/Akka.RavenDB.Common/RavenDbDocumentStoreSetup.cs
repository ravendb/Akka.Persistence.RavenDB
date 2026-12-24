using Akka.Actor.Setup;
using Raven.Client.Documents;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// Configures the shared store of the actor system (<see cref="RavenDbDocumentStore"/>) with the connection of a store that the
    /// application created: its URLs, database, certificate, and the conventions <c>HttpVersion</c>, <c>DisableTcpCompression</c>,
    /// <c>DisableTopologyUpdates</c>, <c>HttpClientType</c> and <c>CreateHttpClient</c>. Its other conventions and its event handlers do not
    /// apply to the shared store.
    /// The application disposes its store after the actor system terminates: the shared store uses the same certificate object.
    /// </summary>
    public sealed class RavenDbDocumentStoreSetup : Setup
    {
        /// <param name="store">The application's store.</param>
        public RavenDbDocumentStoreSetup(IDocumentStore store)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// The application's store.
        /// </summary>
        public IDocumentStore Store { get; }
    }
}

using Akka.Actor.Setup;
using Raven.Client.Documents;

namespace Akka.RavenDb.Common
{
    /// <summary>
    /// Passes a store that the application created as the shared store of the actor system (<see cref="RavenDbDocumentStore"/>).
    /// The application initializes the store and disposes it after the actor system terminates; the plugins never dispose it.
    /// </summary>
    public sealed class RavenDbDocumentStoreSetup : Setup
    {
        /// <param name="store">The initialized store.</param>
        public RavenDbDocumentStoreSetup(DocumentStore store)
        {
            Store = store ?? throw new ArgumentNullException(nameof(store));
        }

        /// <summary>
        /// The shared store.
        /// </summary>
        public DocumentStore Store { get; }
    }
}

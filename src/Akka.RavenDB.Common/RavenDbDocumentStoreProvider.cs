using Akka.Actor;

namespace Akka.RavenDb.Common
{
    internal sealed class RavenDbDocumentStoreProvider : ExtensionIdProvider<RavenDbDocumentStore>
    {
        public override RavenDbDocumentStore CreateExtension(ExtendedActorSystem system) => new(system);
    }
}

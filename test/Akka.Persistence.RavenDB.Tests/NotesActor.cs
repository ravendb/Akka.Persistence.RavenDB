using Akka.Actor;

namespace Akka.Persistence.RavenDb.Tests
{
    /// <summary>
    /// Persists notes and saves them as a snapshot on request, to check that the journal and the snapshot store keep them.
    /// </summary>
    internal sealed class NotesActor : ReceivePersistentActor
    {
        public const string Snapshot = "snapshot";
        public const string Get = "get";

        public sealed record State(string[] Notes, bool RecoveredFromSnapshot);

        private readonly List<string> _notes = [];
        private bool _recoveredFromSnapshot;
        private IActorRef _snapshotRequester;

        public NotesActor(string persistenceId)
        {
            PersistenceId = persistenceId;

            // The snapshot is one string: the plugin's JSON serializer would return an array as a JArray
            Recover<SnapshotOffer>(offer =>
            {
                _notes.AddRange(((string)offer.Snapshot).Split(','));
                _recoveredFromSnapshot = true;
            });
            Recover<string>(note => _notes.Add(note));

            Command<string>(command => command == Get, _ => Sender.Tell(new State(_notes.ToArray(), _recoveredFromSnapshot)));
            Command<string>(command => command == Snapshot, _ =>
            {
                _snapshotRequester = Sender;
                SaveSnapshot(string.Join(",", _notes));
            });
            Command<string>(note => Persist(note, persisted =>
            {
                _notes.Add(persisted);
                Sender.Tell(Done.Instance);
            }));
            Command<SaveSnapshotSuccess>(_ => _snapshotRequester?.Tell(Done.Instance));
            Command<SaveSnapshotFailure>(failure => _snapshotRequester?.Tell(new Status.Failure(failure.Cause)));
        }

        public override string PersistenceId { get; }
    }
}

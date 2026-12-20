using Akka.Actor;
using Akka.Persistence.Query;
using Akka.Persistence.RavenDb.Query;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit;
using Xunit.Abstractions;

namespace Akka.Persistence.RavenDb.Tests
{
    public class RavenDbNestedPersistenceIdSpec : Akka.TestKit.Xunit2.TestKit, IClassFixture<RavenDbFixture>
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private readonly string _databaseName;
        private readonly IActorRef _journal;
        private readonly IActorRef _snapshotStore;

        public RavenDbNestedPersistenceIdSpec(ITestOutputHelper output, RavenDbFixture fixture)
            : base(fixture.CreateSpecConfigAndStore(nameof(RavenDbNestedPersistenceIdSpec), out var databaseName), nameof(RavenDbNestedPersistenceIdSpec), output)
        {
            _databaseName = databaseName;
            _journal = Persistence.Instance.Apply(Sys).JournalFor(null);
            _snapshotStore = Persistence.Instance.Apply(Sys).SnapshotStoreFor(null);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            TestDriverExtension.DeleteDatabase(_databaseName);
        }

        [Fact]
        public void Replay_should_skip_events_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            WriteEvents(parent, 1, 3);
            DeleteEvents(parent, toSequenceNr: 3);
            WriteEvents(nested, 1, 2);

            Assert.Empty(Replay(parent));
        }

        [Fact]
        public void Delete_events_should_keep_events_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            WriteEvents(parent, 1, 2);
            WriteEvents(nested, 1, 2);

            DeleteEvents(parent, toSequenceNr: 2);

            Assert.Equal(new long[] { 1, 2 }, Replay(nested));
        }

        [Fact]
        public void Load_snapshot_should_skip_snapshots_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            SaveSnapshot(parent, 5);
            SaveSnapshot(nested, 10);

            var snapshot = LoadSnapshot(parent);

            Assert.NotNull(snapshot);
            Assert.Equal(parent, snapshot.Metadata.PersistenceId);
            Assert.Equal(5, snapshot.Metadata.SequenceNr);
        }

        [Fact]
        public void Delete_snapshots_should_keep_snapshots_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            SaveSnapshot(parent, 1);
            SaveSnapshot(nested, 1);

            var probe = CreateTestProbe();
            _snapshotStore.Tell(new DeleteSnapshots(parent, SnapshotSelectionCriteria.Latest), probe.Ref);
            probe.ExpectMsg<DeleteSnapshotsSuccess>(Timeout);

            var snapshot = LoadSnapshot(nested);
            Assert.NotNull(snapshot);
            Assert.Equal(nested, snapshot.Metadata.PersistenceId);
        }

        [Fact]
        public async Task Current_events_by_persistence_id_should_skip_events_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            WriteEvents(parent, 1, 2);
            WriteEvents(nested, 1, 2);

            var events = await ReadJournal().CurrentEventsByPersistenceId(parent, 0, long.MaxValue)
                .RunWith(Sink.Seq<EventEnvelope>(), Sys.Materializer()).WaitAsync(Timeout);

            Assert.Equal(new[] { (parent, 1L), (parent, 2L) }, events.Select(e => (e.PersistenceId, e.SequenceNr)));
        }

        [Fact]
        public async Task Events_by_persistence_id_should_skip_events_of_a_nested_persistence_id()
        {
            var (parent, nested) = NewPersistenceIds();
            WriteEvents(parent, 1, 2);
            WriteEvents(nested, 1, 2);

            var events = await ReadJournal().EventsByPersistenceId(parent, 0, 2)
                .RunWith(Sink.Seq<EventEnvelope>(), Sys.Materializer()).WaitAsync(Timeout);

            Assert.Equal(new[] { (parent, 1L), (parent, 2L) }, events.Select(e => (e.PersistenceId, e.SequenceNr)));
        }

        // RavenDB keeps document IDs in order, and "Events/p/" is also the start of "Events/p/nested/"
        private static (string Parent, string Nested) NewPersistenceIds()
        {
            var parent = $"p{Guid.NewGuid():N}";
            return (parent, $"{parent}/nested");
        }

        private RavenDbReadJournal ReadJournal() => Sys.ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);

        private void WriteEvents(string persistenceId, long fromSequenceNr, long toSequenceNr)
        {
            var writes = new List<IPersistentEnvelope>();
            for (var sequenceNr = fromSequenceNr; sequenceNr <= toSequenceNr; sequenceNr++)
                writes.Add(new AtomicWrite(new Persistent($"{persistenceId}-{sequenceNr}", sequenceNr, persistenceId, writerGuid: persistenceId)));

            var probe = CreateTestProbe();
            _journal.Tell(new WriteMessages(writes, probe.Ref, actorInstanceId: 1), probe.Ref);
            probe.ExpectMsg<WriteMessagesSuccessful>(Timeout);
            for (var i = 0; i < writes.Count; i++)
                probe.ExpectMsg<WriteMessageSuccess>(Timeout);
        }

        private void DeleteEvents(string persistenceId, long toSequenceNr)
        {
            var probe = CreateTestProbe();
            _journal.Tell(new DeleteMessagesTo(persistenceId, toSequenceNr, probe.Ref), probe.Ref);
            probe.ExpectMsg<DeleteMessagesSuccess>(Timeout);
        }

        private List<long> Replay(string persistenceId)
        {
            var probe = CreateTestProbe();
            _journal.Tell(new ReplayMessages(1, long.MaxValue, long.MaxValue, persistenceId, probe.Ref), probe.Ref);

            var sequenceNrs = new List<long>();
            while (true)
            {
                var message = probe.ExpectMsg<object>(Timeout);
                switch (message)
                {
                    case ReplayedMessage replayed:
                        sequenceNrs.Add(replayed.Persistent.SequenceNr);
                        break;
                    case RecoverySuccess:
                        return sequenceNrs;
                    default:
                        throw new InvalidOperationException($"Unexpected replay message: {message}");
                }
            }
        }

        private void SaveSnapshot(string persistenceId, long sequenceNr)
        {
            var probe = CreateTestProbe();
            _snapshotStore.Tell(new SaveSnapshot(new SnapshotMetadata(persistenceId, sequenceNr, DateTime.UtcNow), $"{persistenceId}-{sequenceNr}"), probe.Ref);
            probe.ExpectMsg<SaveSnapshotSuccess>(Timeout);
        }

        private SelectedSnapshot LoadSnapshot(string persistenceId)
        {
            var probe = CreateTestProbe();
            _snapshotStore.Tell(new LoadSnapshot(persistenceId, SnapshotSelectionCriteria.Latest, long.MaxValue), probe.Ref);
            return probe.ExpectMsg<LoadSnapshotResult>(Timeout).Snapshot;
        }
    }
}

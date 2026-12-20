using Akka.Configuration;
using Akka.Persistence.Query;
using Akka.Persistence.RavenDb.Query;
using Akka.Streams;
using Akka.Streams.Dsl;
using Xunit.Abstractions;

namespace Akka.Persistence.RavenDb.Tests
{
    public class RavenDbNestedPersistenceIdSpec : RavenDbPluginSpec
    {
        public RavenDbNestedPersistenceIdSpec(ITestOutputHelper output, RavenDbFixture fixture)
            : base(fixture, nameof(RavenDbNestedPersistenceIdSpec), output, Config.Empty)
        {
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
            SnapshotStore.Tell(new DeleteSnapshots(parent, SnapshotSelectionCriteria.Latest), probe.Ref);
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
            var parent = NewPersistenceId();
            return (parent, $"{parent}/nested");
        }

        private RavenDbReadJournal ReadJournal() => Sys.ReadJournalFor<RavenDbReadJournal>(RavenDbReadJournal.Identifier);

        private void DeleteEvents(string persistenceId, long toSequenceNr)
        {
            var probe = CreateTestProbe();
            Journal.Tell(new DeleteMessagesTo(persistenceId, toSequenceNr, probe.Ref), probe.Ref);
            probe.ExpectMsg<DeleteMessagesSuccess>(Timeout);
        }
    }
}

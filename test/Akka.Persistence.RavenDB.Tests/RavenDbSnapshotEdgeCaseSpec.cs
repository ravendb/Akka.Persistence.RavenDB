using Akka.Configuration;
using Xunit.Abstractions;

namespace Akka.Persistence.RavenDb.Tests
{
    public class RavenDbSnapshotEdgeCaseSpec : RavenDbPluginSpec
    {
        public RavenDbSnapshotEdgeCaseSpec(ITestOutputHelper output, RavenDbFixture fixture)
            : base(fixture, nameof(RavenDbSnapshotEdgeCaseSpec), output, Config.Empty)
        {
        }

        [Fact]
        public void Delete_snapshot_should_succeed_when_the_snapshot_does_not_exist()
        {
            var probe = CreateTestProbe();

            SnapshotStore.Tell(new DeleteSnapshot(new SnapshotMetadata(NewPersistenceId(), 3, DateTime.MinValue)), probe.Ref);

            probe.ExpectMsg<DeleteSnapshotSuccess>(Timeout);
        }

        [Fact]
        public void Load_snapshot_should_find_a_snapshot_at_sequence_number_zero()
        {
            var persistenceId = NewPersistenceId();
            SaveSnapshot(persistenceId, 0);

            var snapshot = LoadSnapshot(persistenceId);

            Assert.NotNull(snapshot);
            Assert.Equal(0, snapshot.Metadata.SequenceNr);
        }

        [Fact]
        public void Delete_snapshots_should_delete_a_snapshot_at_sequence_number_zero()
        {
            var persistenceId = NewPersistenceId();
            SaveSnapshot(persistenceId, 0);
            var probe = CreateTestProbe();

            SnapshotStore.Tell(new DeleteSnapshots(persistenceId, SnapshotSelectionCriteria.Latest), probe.Ref);
            probe.ExpectMsg<DeleteSnapshotsSuccess>(Timeout);

            Assert.Null(LoadSnapshot(persistenceId));
        }
    }
}

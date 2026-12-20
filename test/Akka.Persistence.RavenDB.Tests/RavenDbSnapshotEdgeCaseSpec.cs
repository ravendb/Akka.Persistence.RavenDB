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
    }
}

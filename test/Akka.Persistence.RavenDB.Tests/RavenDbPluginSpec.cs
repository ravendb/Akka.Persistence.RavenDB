using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using Xunit.Abstractions;

namespace Akka.Persistence.RavenDb.Tests
{
    // Sends the plugin the messages Akka sends, without a persistent actor
    public abstract class RavenDbPluginSpec : Akka.TestKit.Xunit2.TestKit, IClassFixture<RavenDbFixture>
    {
        protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        private readonly string _databaseName;

        protected RavenDbPluginSpec(RavenDbFixture fixture, string name, ITestOutputHelper output, Config config)
            : base(config.WithFallback(fixture.CreateSpecConfigAndStore(name, out var databaseName)), name, output)
        {
            _databaseName = databaseName;
            Journal = Persistence.Instance.Apply(Sys).JournalFor(null);
            SnapshotStore = Persistence.Instance.Apply(Sys).SnapshotStoreFor(null);
        }

        protected IActorRef Journal { get; }

        protected IActorRef SnapshotStore { get; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            TestDriverExtension.DeleteDatabase(_databaseName);
        }

        protected static string NewPersistenceId() => $"p{Guid.NewGuid():N}";

        protected void WriteEvents(string persistenceId, long fromSequenceNr, long toSequenceNr)
        {
            var writes = new List<IPersistentEnvelope>();
            for (var sequenceNr = fromSequenceNr; sequenceNr <= toSequenceNr; sequenceNr++)
                writes.Add(new AtomicWrite(new Persistent($"{persistenceId}-{sequenceNr}", sequenceNr, persistenceId, writerGuid: persistenceId)));

            var probe = CreateTestProbe();
            Journal.Tell(new WriteMessages(writes, probe.Ref, actorInstanceId: 1), probe.Ref);
            probe.ExpectMsg<WriteMessagesSuccessful>(Timeout);
            for (var i = 0; i < writes.Count; i++)
                probe.ExpectMsg<WriteMessageSuccess>(Timeout);
        }

        protected List<long> Replay(string persistenceId) => CollectReplay(StartReplay(persistenceId));

        protected TestProbe StartReplay(string persistenceId)
        {
            var probe = CreateTestProbe();
            Journal.Tell(new ReplayMessages(1, long.MaxValue, long.MaxValue, persistenceId, probe.Ref), probe.Ref);
            return probe;
        }

        protected static List<long> CollectReplay(TestProbe probe)
        {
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
                        throw new InvalidOperationException($"Unexpected replay message after [{string.Join(", ", sequenceNrs)}]: {message}");
                }
            }
        }

        protected void SaveSnapshot(string persistenceId, long sequenceNr)
        {
            var probe = CreateTestProbe();
            SnapshotStore.Tell(new SaveSnapshot(new SnapshotMetadata(persistenceId, sequenceNr, DateTime.UtcNow), $"{persistenceId}-{sequenceNr}"), probe.Ref);
            probe.ExpectMsg<SaveSnapshotSuccess>(Timeout);
        }

        protected SelectedSnapshot LoadSnapshot(string persistenceId)
        {
            var probe = CreateTestProbe();
            SnapshotStore.Tell(new LoadSnapshot(persistenceId, SnapshotSelectionCriteria.Latest, long.MaxValue), probe.Ref);
            return probe.ExpectMsg<LoadSnapshotResult>(Timeout).Snapshot;
        }
    }
}

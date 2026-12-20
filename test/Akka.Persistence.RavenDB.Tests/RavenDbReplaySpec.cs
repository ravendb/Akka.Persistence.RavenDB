using Akka.Configuration;
using Akka.Persistence.RavenDb.Journal.Types;
using Raven.Client.Documents.Session;
using Xunit.Abstractions;

namespace Akka.Persistence.RavenDb.Tests
{
    public class RavenDbReplaySpec : RavenDbPluginSpec
    {
        public RavenDbReplaySpec(ITestOutputHelper output, RavenDbFixture fixture)
            : base(fixture, nameof(RavenDbReplaySpec), output, LaggingJournalConfig())
        {
        }

        [Fact]
        public void Replay_should_deliver_each_event_once_after_waiting_for_a_lagging_node()
        {
            var persistenceId = NewPersistenceId();
            WriteEvents(persistenceId, 1, 3);
            LaggingRavenDbJournal.HighestSequenceNr[persistenceId] = 4;

            var probe = StartReplay(persistenceId);

            // The node has only events 1..3, so the replay waits for event 4 until the node receives it
            Assert.True(LaggingRavenDbJournal.WaitForReplayAsync(persistenceId, 3).Wait(Timeout), "Event 3 was not replayed");
            WriteEvents(persistenceId, 4, 4);

            Assert.Equal(new long[] { 1, 2, 3, 4 }, CollectReplay(probe));
        }

        [Fact]
        public async Task Replay_should_not_fail_when_the_node_has_no_event_metadata_yet()
        {
            var persistenceId = NewPersistenceId();
            WriteEvents(persistenceId, 1, 1);

            // A RavenDB node that is behind may not have the metadata document yet, while the cluster reports event 1
            await DeleteEventMetadataAsync(persistenceId);
            LaggingRavenDbJournal.HighestSequenceNr[persistenceId] = 1;

            Assert.Equal(new long[] { 1 }, Replay(persistenceId));
        }

        private async Task DeleteEventMetadataAsync(string persistenceId)
        {
            using var store = new RavenDbStore(RavenDbPersistence.Get(Sys).JournalConfiguration);
            using var session = store.Instance.OpenAsyncSession(new SessionOptions { TransactionMode = TransactionMode.ClusterWide });
            var metadata = await session.LoadAsync<EventMetadata>(store.GetEventMetadataId(persistenceId));
            session.Delete(metadata);
            await session.SaveChangesAsync();
        }

        private static Config LaggingJournalConfig()
        {
            var journalType = typeof(LaggingRavenDbJournal);
            return ConfigurationFactory.ParseString($"akka.persistence.journal.ravendb.class = \"{journalType.FullName}, {journalType.Assembly.GetName().Name}\"");
        }
    }
}

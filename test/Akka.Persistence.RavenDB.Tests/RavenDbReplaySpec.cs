using Akka.Configuration;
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

        private static Config LaggingJournalConfig()
        {
            var journalType = typeof(LaggingRavenDbJournal);
            return ConfigurationFactory.ParseString($"akka.persistence.journal.ravendb.class = \"{journalType.FullName}, {journalType.Assembly.GetName().Name}\"");
        }
    }
}

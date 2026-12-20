using System.Collections.Concurrent;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.RavenDb.Journal;

namespace Akka.Persistence.RavenDb.Tests
{
    // Simulates a RavenDB node that is behind the cluster: the highest sequence number can be set above what the node has
    public sealed class LaggingRavenDbJournal : RavenDbJournal
    {
        public static readonly ConcurrentDictionary<string, long> HighestSequenceNr = new();

        private static readonly ConcurrentDictionary<(string PersistenceId, long SequenceNr), TaskCompletionSource<bool>> Replayed = new();

        public LaggingRavenDbJournal(Config config) : base(config)
        {
        }

        // Completes when the journal hands this event to the replay, before Akka's replay filter buffers it
        public static Task WaitForReplayAsync(string persistenceId, long sequenceNr) => GetReplayed(persistenceId, sequenceNr).Task;

        public override async Task<long> ReadHighestSequenceNrAsync(string persistenceId, long fromSequenceNr, CancellationToken cancellationToken)
        {
            var highest = await base.ReadHighestSequenceNrAsync(persistenceId, fromSequenceNr, cancellationToken);
            return HighestSequenceNr.TryGetValue(persistenceId, out var lagging) ? Math.Max(highest, lagging) : highest;
        }

        public override Task ReplayMessagesAsync(IActorContext context, string persistenceId, long fromSequenceNr, long toSequenceNr, long max,
            Action<IPersistentRepresentation> recoveryCallback)
        {
            return base.ReplayMessagesAsync(context, persistenceId, fromSequenceNr, toSequenceNr, max, persistent =>
            {
                recoveryCallback(persistent);
                GetReplayed(persistenceId, persistent.SequenceNr).TrySetResult(true);
            });
        }

        private static TaskCompletionSource<bool> GetReplayed(string persistenceId, long sequenceNr) =>
            Replayed.GetOrAdd((persistenceId, sequenceNr), _ => new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}

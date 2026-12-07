namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// A lease as read from RavenDB: its owner and time, and the compare-exchange index of that version.
    /// </summary>
    internal sealed class LeaseResource
    {
        public LeaseResource(string owner, DateTimeOffset time, long index)
        {
            Owner = owner;
            Time = time;
            Index = index;
        }

        public string Owner { get; }

        public DateTimeOffset Time { get; }

        /// <summary>
        /// The compare-exchange index of this version; a write or delete succeeds only with the current index.
        /// </summary>
        public long Index { get; }

        public override string ToString() => $"{nameof(LeaseResource)}(Owner: {Owner}, Time: {Time:O}, Index: {Index})";
    }
}

namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// A lease as stored in RavenDB: its owner, and the compare-exchange index of that version.
    /// </summary>
    internal sealed class LeaseResource
    {
        public LeaseResource(string owner, long index)
        {
            Owner = owner;
            Index = index;
        }

        public string Owner { get; }

        /// <summary>
        /// The compare-exchange index of this version; a write or delete succeeds only with the current index.
        /// </summary>
        public long Index { get; }

        public override string ToString() => $"{nameof(LeaseResource)}(Owner: {Owner}, Index: {Index})";
    }
}

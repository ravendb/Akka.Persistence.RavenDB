namespace Akka.Coordination.RavenDb.Types
{
    /// <summary>
    /// The value stored in the lease's compare-exchange entry.
    /// </summary>
    internal sealed class LeaseBody
    {
        /// <summary>
        /// The owner holding the lease.
        /// </summary>
        public string Owner { get; set; } = "";

        /// <summary>
        /// When the owner last acquired or refreshed the lease (UTC).
        /// </summary>
        public DateTimeOffset Time { get; set; }
    }
}

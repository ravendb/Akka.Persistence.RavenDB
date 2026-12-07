namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// The result of a conditional lease write.
    /// </summary>
    internal sealed class LeaseWriteResult
    {
        public LeaseWriteResult(bool successful, LeaseResource? current)
        {
            Successful = successful;
            Current = current;
        }

        /// <summary>
        /// Whether the write was applied, i.e. the stored index was the expected one.
        /// </summary>
        public bool Successful { get; }

        /// <summary>
        /// The lease after the call: the written one on success, otherwise the current one,
        /// or <c>null</c> when the lease doesn't exist.
        /// </summary>
        public LeaseResource? Current { get; }

        public override string ToString() => $"{nameof(LeaseWriteResult)}(Successful: {Successful}, Current: {Current?.ToString() ?? "none"})";
    }
}

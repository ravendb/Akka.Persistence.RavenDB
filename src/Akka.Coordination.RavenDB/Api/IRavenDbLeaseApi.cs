namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// Reads and conditionally changes leases stored in RavenDB.
    /// A lease is free when it doesn't exist; a write or delete is applied only if nobody changed the lease
    /// since the caller read it (the stored index is still the expected one).
    /// </summary>
    internal interface IRavenDbLeaseApi
    {
        /// <summary>
        /// Reads the lease, or returns <c>null</c> when it doesn't exist.
        /// </summary>
        Task<LeaseResource?> ReadAsync(string leaseName, CancellationToken cancellationToken);

        /// <summary>
        /// Writes the lease with the given owner and the current time, only if its index is still <paramref name="expectedIndex"/>.
        /// An expected index of 0 writes only if the lease doesn't exist.
        /// </summary>
        Task<LeaseWriteResult> WriteAsync(string leaseName, string owner, long expectedIndex, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the lease only if its index is still <paramref name="expectedIndex"/>.
        /// Returns <c>true</c> when the lease was deleted.
        /// </summary>
        Task<bool> DeleteAsync(string leaseName, long expectedIndex, CancellationToken cancellationToken);
    }
}

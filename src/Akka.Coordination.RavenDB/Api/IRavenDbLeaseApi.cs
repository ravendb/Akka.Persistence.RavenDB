namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// Conditionally changes leases stored in RavenDB.
    /// A lease is free when it doesn't exist; a write or delete is applied only if the stored index is still the
    /// expected one, and a rejected call returns the lease as it is now.
    /// </summary>
    internal interface IRavenDbLeaseApi
    {
        /// <summary>
        /// Writes the lease with the given owner, only if its index is still <paramref name="expectedIndex"/>.
        /// An expected index of 0 writes only if the lease doesn't exist.
        /// RavenDB removes the lease after <paramref name="expires"/> (UTC), unless a later write moves it.
        /// </summary>
        Task<LeaseWriteResult> WriteAsync(string leaseName, string owner, long expectedIndex, DateTime expires, CancellationToken cancellationToken);

        /// <summary>
        /// Deletes the lease only if its index is still <paramref name="expectedIndex"/>.
        /// On failure the result holds the current lease, or no lease when it doesn't exist.
        /// </summary>
        Task<LeaseWriteResult> DeleteAsync(string leaseName, long expectedIndex, CancellationToken cancellationToken);
    }
}

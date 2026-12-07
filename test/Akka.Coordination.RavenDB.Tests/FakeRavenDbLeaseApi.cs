using Akka.Actor;
using Akka.Coordination.RavenDb.Api;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// An <see cref="IRavenDbLeaseApi"/> that sends every call to a probe and returns the probe's reply,
    /// so a test decides what RavenDB answers and when. A <see cref="Status.Failure"/> reply makes the call throw its cause.
    /// </summary>
    internal sealed class FakeRavenDbLeaseApi : IRavenDbLeaseApi
    {
        public sealed record ReadCall(string LeaseName);

        public sealed record WriteCall(string LeaseName, string Owner, long ExpectedIndex);

        public sealed record DeleteCall(string LeaseName, long ExpectedIndex);

        // The reply to a ReadCall; Lease is null when the lease does not exist (a probe cannot reply with null)
        public sealed record ReadReply(LeaseResource? Lease);

        private readonly IActorRef _reads;
        private readonly IActorRef _writes;
        private readonly IActorRef _deletes;

        public FakeRavenDbLeaseApi(IActorRef reads, IActorRef writes, IActorRef deletes)
        {
            _reads = reads;
            _writes = writes;
            _deletes = deletes;
        }

        public async Task<LeaseResource?> ReadAsync(string leaseName, CancellationToken cancellationToken)
        {
            var reply = await _reads.Ask<ReadReply>(new ReadCall(leaseName), cancellationToken).ConfigureAwait(false);
            return reply.Lease;
        }

        public Task<LeaseWriteResult> WriteAsync(string leaseName, string owner, long expectedIndex, CancellationToken cancellationToken)
            => _writes.Ask<LeaseWriteResult>(new WriteCall(leaseName, owner, expectedIndex), cancellationToken);

        public Task<bool> DeleteAsync(string leaseName, long expectedIndex, CancellationToken cancellationToken)
            => _deletes.Ask<bool>(new DeleteCall(leaseName, expectedIndex), cancellationToken);
    }
}

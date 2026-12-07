using Akka.Coordination.RavenDb.Types;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.CompareExchange;
using Raven.Client.Exceptions;

namespace Akka.Coordination.RavenDb.Api
{
    /// <summary>
    /// Stores each lease as a compare-exchange value; the compare-exchange index makes writes and deletes conditional.
    /// </summary>
    internal sealed class RavenDbLeaseApi : IRavenDbLeaseApi
    {
        public const string KeyPrefix = "akka/lease/";

        private readonly IDocumentStore _store;

        public RavenDbLeaseApi(IDocumentStore store)
        {
            _store = store;
        }

        public async Task<LeaseResource?> ReadAsync(string leaseName, CancellationToken cancellationToken)
        {
            var result = await SendAsync(
                    new GetCompareExchangeValueOperation<LeaseBody>(KeyPrefix + leaseName),
                    leaseName, "read", cancellationToken)
                .ConfigureAwait(false);

            return result is null
                ? null
                : new LeaseResource(result.Value.Owner, result.Value.Time, result.Index);
        }

        public async Task<LeaseWriteResult> WriteAsync(string leaseName, string owner, long expectedIndex, CancellationToken cancellationToken)
        {
            var body = new LeaseBody
            {
                Owner = owner,
                Time = DateTimeOffset.UtcNow
            };

            var result = await SendAsync(
                    new PutCompareExchangeValueOperation<LeaseBody>(KeyPrefix + leaseName, body, expectedIndex),
                    leaseName, "write", cancellationToken)
                .ConfigureAwait(false);

            // On failure the result holds the current lease, or no value when the lease doesn't exist
            var current = result.Value is null
                ? null
                : new LeaseResource(result.Value.Owner, result.Value.Time, result.Index);

            return new LeaseWriteResult(result.Successful, current);
        }

        public async Task<bool> DeleteAsync(string leaseName, long expectedIndex, CancellationToken cancellationToken)
        {
            var result = await SendAsync(
                    new DeleteCompareExchangeValueOperation<LeaseBody>(KeyPrefix + leaseName, expectedIndex),
                    leaseName, "delete", cancellationToken)
                .ConfigureAwait(false);

            return result.Successful;
        }

        // Sends a RavenDB operation and translates its failures into the exceptions Akka expects from a lease
        private async Task<T> SendAsync<T>(IOperation<T> operation, string leaseName, string action, CancellationToken cancellationToken)
        {
            try
            {
                return await _store.Operations.SendAsync(operation, token: cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is OperationCanceledException || e is TimeoutException)
            {
                throw new LeaseTimeoutException($"Timed out while trying to {action} lease '{leaseName}'", e);
            }
            catch (RavenException e)
            {
                throw new LeaseException($"Failed to {action} lease '{leaseName}'", e);
            }
        }
    }
}

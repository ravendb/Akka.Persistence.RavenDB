using Akka.Coordination.RavenDb.Api;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// Passes the calls to a real API, but lets a test hold deletes, fail deletes, fail writes or hang writes,
    /// to create timings that a real server doesn't produce on demand.
    /// </summary>
    internal sealed class ControlledLeaseApi : IRavenDbLeaseApi
    {
        private readonly IRavenDbLeaseApi _inner;
        private readonly TaskCompletionSource<bool> _deleteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _deleteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ControlledLeaseApi(IRavenDbLeaseApi inner)
        {
            _inner = inner;
        }

        /// <summary>
        /// Deletes wait until <see cref="OpenDeletes"/> is called.
        /// </summary>
        public bool HoldDeletes { get; set; }

        /// <summary>
        /// Deletes fail with this exception.
        /// </summary>
        public Exception? DeleteError { get; set; }

        /// <summary>
        /// Writes never answer; they end only when their token is canceled.
        /// </summary>
        public bool HangWrites { get; set; }

        /// <summary>
        /// Writes fail at once with this exception.
        /// </summary>
        public Exception? WriteError { get; set; }

        /// <summary>
        /// Completes when the first delete starts.
        /// </summary>
        public Task DeleteStarted => _deleteStarted.Task;

        public void OpenDeletes() => _deleteGate.TrySetResult(true);

        public async Task<LeaseWriteResult> WriteAsync(string leaseName, string owner, long expectedIndex, DateTime expires,
            CancellationToken cancellationToken)
        {
            if (WriteError is not null)
                throw WriteError;

            if (HangWrites)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            return await _inner.WriteAsync(leaseName, owner, expectedIndex, expires, cancellationToken);
        }

        public async Task<LeaseWriteResult> DeleteAsync(string leaseName, long expectedIndex, CancellationToken cancellationToken)
        {
            _deleteStarted.TrySetResult(true);

            if (DeleteError is not null)
                throw DeleteError;

            if (HoldDeletes)
                await _deleteGate.Task;

            return await _inner.DeleteAsync(leaseName, expectedIndex, cancellationToken);
        }
    }
}

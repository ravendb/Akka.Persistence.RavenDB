using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// Wraps the real API, so a test can hold, hang or fail writes and hang lookups at an exact moment.
    /// </summary>
    internal sealed class ControlledDiscoveryApi : IRavenDbDiscoveryApi
    {
        private readonly IRavenDbDiscoveryApi _inner;
        private readonly TaskCompletionSource _putStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _putReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _putFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _putsFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holdNextPut;
        private int _putsToFail;
        private volatile bool _hangPuts;
        private volatile bool _hangLookups;

        public ControlledDiscoveryApi(IRavenDbDiscoveryApi inner) => _inner = inner;

        /// <summary>
        /// Completes when a held or hanging write has started.
        /// </summary>
        public Task PutStarted => _putStarted.Task;

        /// <summary>
        /// Completes when the held write, once released, has been written; fails when that write fails.
        /// </summary>
        public Task PutFinished => _putFinished.Task;

        /// <summary>
        /// Completes when the writes given to <see cref="FailNextPuts"/> have all failed.
        /// </summary>
        public Task PutsFailed => _putsFailed.Task;

        /// <summary>
        /// When true, writes never answer and ignore their token, like a request to a server that does not respond.
        /// </summary>
        public bool HangPuts
        {
            get => _hangPuts;
            set => _hangPuts = value;
        }

        /// <summary>
        /// When true, lookups never answer and ignore their token, like a request to a server that does not respond.
        /// </summary>
        public bool HangLookups
        {
            get => _hangLookups;
            set => _hangLookups = value;
        }

        /// <summary>
        /// Holds the next write until <see cref="ReleasePut"/>. The held write is then sent without the caller's token,
        /// like a request the server has already received: cancelling the caller does not stop it.
        /// </summary>
        public void HoldNextPut() => Interlocked.Exchange(ref _holdNextPut, 1);

        public void ReleasePut() => _putReleased.TrySetResult();

        /// <summary>
        /// Makes the next <paramref name="count"/> writes fail without reaching RavenDB.
        /// </summary>
        public void FailNextPuts(int count) => Interlocked.Exchange(ref _putsToFail, count);

        public async Task PutAsync(CancellationToken token)
        {
            if (HangPuts)
            {
                _putStarted.TrySetResult();
                await new TaskCompletionSource().Task;
            }

            if (Volatile.Read(ref _putsToFail) > 0)
            {
                if (Interlocked.Decrement(ref _putsToFail) == 0)
                    _putsFailed.TrySetResult();

                throw new InvalidOperationException("Write failed by the test");
            }

            if (Interlocked.Exchange(ref _holdNextPut, 0) == 0)
            {
                await _inner.PutAsync(token);
                return;
            }

            _putStarted.TrySetResult();
            await _putReleased.Task;
            try
            {
                await _inner.PutAsync(CancellationToken.None);
                _putFinished.TrySetResult();
            }
            catch (Exception e)
            {
                _putFinished.TrySetException(e);
                throw;
            }
        }

        public Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token)
            => HangLookups ? new TaskCompletionSource<IReadOnlyList<DiscoveryMember>>().Task : _inner.GetLiveAsync(serviceName, token);

        public Task DeleteAsync(CancellationToken token) => _inner.DeleteAsync(token);
    }
}

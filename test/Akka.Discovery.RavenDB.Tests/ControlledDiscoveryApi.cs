using Akka.Discovery.RavenDb.Api;
using Akka.Discovery.RavenDb.Types;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// Wraps the real API, so a test can hold a write or hang lookups at an exact moment.
    /// </summary>
    internal sealed class ControlledDiscoveryApi : IRavenDbDiscoveryApi
    {
        private readonly IRavenDbDiscoveryApi _inner;
        private readonly TaskCompletionSource _putStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _putReleased = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _putFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holdNextPut;
        private volatile bool _hangLookups;

        public ControlledDiscoveryApi(IRavenDbDiscoveryApi inner) => _inner = inner;

        /// <summary>
        /// Completes when the held write has started.
        /// </summary>
        public Task PutStarted => _putStarted.Task;

        /// <summary>
        /// Completes when the held write, once released, has been written.
        /// </summary>
        public Task PutFinished => _putFinished.Task;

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

        public async Task PutAsync(CancellationToken token)
        {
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
            }
            finally
            {
                _putFinished.TrySetResult();
            }
        }

        public Task<IReadOnlyList<DiscoveryMember>> GetLiveAsync(string serviceName, CancellationToken token)
            => HangLookups ? new TaskCompletionSource<IReadOnlyList<DiscoveryMember>>().Task : _inner.GetLiveAsync(serviceName, token);

        public Task DeleteAsync(CancellationToken token) => _inner.DeleteAsync(token);
    }
}

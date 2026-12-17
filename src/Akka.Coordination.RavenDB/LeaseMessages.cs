using Akka.Actor;

namespace Akka.Coordination.RavenDb
{
    /// <summary>
    /// The messages of the lease actor in <see cref="RavenDbLease"/>. They never leave the process, and
    /// <see cref="Acquire"/> holds a delegate, so Akka's serialization check (serialize-messages) is skipped for them.
    /// </summary>
    internal static class LeaseMessages
    {
        /// <summary>
        /// Sent by <see cref="RavenDbLease.Acquire(Action{Exception})"/>: take the lease, and call
        /// <see cref="OnLost"/> if it is lost later.
        /// </summary>
        public sealed class Acquire : INoSerializationVerificationNeeded
        {
            public Acquire(Action<Exception>? onLost) => OnLost = onLost;

            public Action<Exception>? OnLost { get; }
        }

        /// <summary>
        /// Sent by <see cref="RavenDbLease.Release"/>: give the lease back.
        /// </summary>
        public sealed class Release : INoSerializationVerificationNeeded
        {
            public static readonly Release Instance = new();
        }

        /// <summary>
        /// Sent by the lease actor's own timer: refresh the lease.
        /// </summary>
        public sealed class Heartbeat : INoSerializationVerificationNeeded
        {
            public static readonly Heartbeat Instance = new();
        }

        /// <summary>
        /// Sent by the lease actor's own timer at the deadline: the lease was not refreshed in time.
        /// </summary>
        public sealed class Expire : INoSerializationVerificationNeeded
        {
            public static readonly Expire Instance = new();
        }
    }
}

using Akka.Actor;
using Akka.Configuration;
using Akka.Coordination.RavenDb.Api;
using Akka.TestKit;
using Akka.Util;
using Xunit.Abstractions;
using static Akka.Coordination.RavenDb.Tests.FakeRavenDbLeaseApi;

namespace Akka.Coordination.RavenDb.Tests
{
    /// <summary>
    /// Runs a <see cref="LeaseActor"/> against <see cref="FakeRavenDbLeaseApi"/>: the reads, writes and deletes
    /// arrive at probes, and the test replies to them.
    /// </summary>
    public abstract class LeaseActorTestBase : Akka.TestKit.Xunit2.TestKit
    {
        protected const string LeaseName = "test-lease";
        protected const string OwnerName = "owner-1";

        // A test ends long before the first heartbeat (1s), and an acquire may take up to half the heartbeat timeout (5s),
        // so a slow test machine doesn't change the outcome; the long operation timeout never cancels a call
        protected static readonly LeaseSettings Settings = new(
            LeaseName,
            OwnerName,
            new TimeoutSettings(
                heartbeatInterval: TimeSpan.FromSeconds(1),
                heartbeatTimeout: TimeSpan.FromSeconds(10),
                operationTimeout: TimeSpan.FromSeconds(10)),
            Config.Empty);

        protected LeaseActorTestBase(ITestOutputHelper output)
            : base("akka.loglevel = DEBUG", output)
        {
            ReadProbe = CreateTestProbe();
            WriteProbe = CreateTestProbe();
            DeleteProbe = CreateTestProbe();
            SenderProbe = CreateTestProbe();
            Granted = new AtomicBoolean();

            var api = new FakeRavenDbLeaseApi(ReadProbe.Ref, WriteProbe.Ref, DeleteProbe.Ref);
            Lease = ActorOfAsTestFSMRef<LeaseActor, LeaseActor.IState, LeaseActor.IData>(LeaseActor.Props(api, Settings, Granted));
        }

        private protected TestFSMRef<LeaseActor, LeaseActor.IState, LeaseActor.IData> Lease { get; }
        protected TestProbe ReadProbe { get; }
        protected TestProbe WriteProbe { get; }
        protected TestProbe DeleteProbe { get; }

        // Plays the lease user: sends Acquire and Release and receives the answers
        protected TestProbe SenderProbe { get; }

        // The flag behind Lease.CheckLease()
        protected AtomicBoolean Granted { get; }

        // A lease time that is far past the expiry of the test settings
        protected static DateTimeOffset ExpiredTime => DateTimeOffset.UtcNow - Settings.TimeoutSettings.HeartbeatTimeout - Settings.TimeoutSettings.HeartbeatTimeout;

        protected void Acquire(Action<Exception?>? leaseLostCallback = null)
            => Lease.Tell(new LeaseActor.Acquire(leaseLostCallback), SenderProbe.Ref);

        protected void ExpectRead()
            => ReadProbe.ExpectMsg(new ReadCall(LeaseName));

        // Answers the pending read; null means the lease does not exist
        private protected void ReplyToRead(LeaseResource? lease)
            => ReadProbe.Reply(new ReadReply(lease));

        protected void ExpectWrite(long expectedIndex)
            => WriteProbe.ExpectMsg(new WriteCall(LeaseName, OwnerName, expectedIndex));

        // Answers the pending write: applied with the new index (the lease is ours)
        protected void ReplyWriteApplied(long newIndex)
            => WriteProbe.Reply(new LeaseWriteResult(true, new LeaseResource(OwnerName, DateTimeOffset.UtcNow, newIndex)));

        // Answers the pending write: rejected, with the current lease (null when it doesn't exist)
        private protected void ReplyWriteRejected(LeaseResource? current)
            => WriteProbe.Reply(new LeaseWriteResult(false, current));

        // Acquire, find no lease, and stop at the write with index 0: the actor is in Granting
        protected void AcquireUntilWrite(Action<Exception?>? leaseLostCallback = null)
        {
            Acquire(leaseLostCallback);
            ExpectRead();
            ReplyToRead(null);
            ExpectWrite(0);
        }

        // Acquire a missing lease until it is granted with the given index; heartbeats start now (every second)
        protected void AcquireUntilGranted(long index, Action<Exception?>? leaseLostCallback = null)
        {
            AcquireUntilWrite(leaseLostCallback);
            ReplyWriteApplied(index);
            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            AwaitState(LeaseActor.Granted.Instance);
        }

        protected void ExpectDelete(long expectedIndex)
            => DeleteProbe.ExpectMsg(new DeleteCall(LeaseName, expectedIndex));

        private protected void AwaitState(LeaseActor.IState expected)
            => AwaitAssert(() => Assert.Same(expected, Lease.StateName));

        private protected TData AwaitStateData<TData>() where TData : LeaseActor.IData
        {
            TData? data = default;
            AwaitAssert(() => data = Assert.IsType<TData>(Lease.StateData));
            return data!;
        }
    }
}

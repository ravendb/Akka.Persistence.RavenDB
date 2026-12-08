using Akka.Actor;
using Akka.Coordination.RavenDb.Api;
using Xunit.Abstractions;

namespace Akka.Coordination.RavenDb.Tests
{
    public class LeaseActorSpec : LeaseActorTestBase
    {
        public LeaseActorSpec(ITestOutputHelper output) : base(output)
        {
        }

        #region Idle and PendingRead

        [Fact]
        public void Acquire_should_read_the_lease_first()
        {
            Acquire();

            ExpectRead();
            AwaitState(LeaseActor.PendingRead.Instance);
            var data = AwaitStateData<LeaseActor.PendingReadData>();
            Assert.Equal(SenderProbe.Ref, data.ReplyTo);
        }

        [Fact]
        public void Acquire_after_this_actor_deleted_the_lease_should_create_it_without_reading()
        {
            Lease.SetState(LeaseActor.Idle.Instance, LeaseActor.LeaseDeleted.Instance);

            Acquire();

            ExpectWrite(0);
            ReadProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Granting.Instance);
            var data = AwaitStateData<LeaseActor.OperationInProgress>();
            Assert.Equal(0, data.Index);
            Assert.Equal(SenderProbe.Ref, data.ReplyTo);
        }

        [Fact]
        public void Missing_lease_should_be_created_with_index_zero()
        {
            Acquire();
            ExpectRead();

            ReplyToRead(null);

            ExpectWrite(0);
            AwaitState(LeaseActor.Granting.Instance);
            var data = AwaitStateData<LeaseActor.OperationInProgress>();
            Assert.Equal(0, data.Index);
            Assert.Equal(SenderProbe.Ref, data.ReplyTo);
        }

        [Fact]
        public void Lease_held_by_another_owner_should_be_reported_as_taken()
        {
            Acquire();
            ExpectRead();

            ReplyToRead(new LeaseResource("owner-2", DateTimeOffset.UtcNow, 5));

            SenderProbe.ExpectMsg<LeaseActor.LeaseTaken>();
            WriteProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
        }

        [Fact]
        public void Expired_lease_of_another_owner_should_be_taken_over_with_its_index()
        {
            Acquire();
            ExpectRead();

            ReplyToRead(new LeaseResource("crashed-owner", ExpiredTime, 5));

            ExpectWrite(5);
            SenderProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Granting.Instance);
            Assert.Equal(5, AwaitStateData<LeaseActor.OperationInProgress>().Index);
        }

        [Fact]
        public void Own_lease_within_timeout_should_be_granted_without_writing()
        {
            // The same owner held the lease before a restart and its heartbeats are still fresh
            Acquire();
            ExpectRead();

            ReplyToRead(new LeaseResource(OwnerName, DateTimeOffset.UtcNow, 5));

            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            AwaitState(LeaseActor.Granted.Instance);
            Assert.Equal(5, AwaitStateData<LeaseActor.GrantedIndex>().Index);
            Assert.True(Granted.Value);
            WriteProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public void Expired_own_lease_should_be_renewed_before_it_is_granted()
        {
            // Another owner may be taking the expired lease right now, so the time must be written first
            Acquire();
            ExpectRead();

            ReplyToRead(new LeaseResource(OwnerName, ExpiredTime, 5));

            ExpectWrite(5);
            SenderProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Granting.Instance);
        }

        [Fact]
        public void Lease_lost_callback_should_be_kept_while_acquiring()
        {
            Action<Exception?> callback = _ => { };
            Acquire(callback);
            ExpectRead();

            ReplyToRead(null);

            ExpectWrite(0);
            Assert.Same(callback, AwaitStateData<LeaseActor.OperationInProgress>().LeaseLostCallback);
        }

        [Fact]
        public void Read_failure_should_be_reported_and_the_next_acquire_should_read_again()
        {
            var failure = new LeaseException("RavenDB is down");
            Acquire();
            ExpectRead();

            ReadProbe.Reply(new Status.Failure(failure));

            Assert.Same(failure, SenderProbe.ExpectMsg<Status.Failure>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            Acquire();
            ExpectRead();
        }

        #endregion

        #region Granting

        [Fact]
        public void Applied_write_should_grant_the_lease_with_the_new_index()
        {
            AcquireUntilWrite();

            ReplyWriteApplied(41);

            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            AwaitState(LeaseActor.Granted.Instance);
            Assert.Equal(41, AwaitStateData<LeaseActor.GrantedIndex>().Index);
            Assert.True(Granted.Value);
        }

        [Fact]
        public void Granted_lease_should_keep_the_lease_lost_callback()
        {
            Action<Exception?> callback = _ => { };
            AcquireUntilWrite(callback);

            ReplyWriteApplied(41);

            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            Assert.Same(callback, AwaitStateData<LeaseActor.GrantedIndex>().LeaseLostCallback);
        }

        [Fact]
        public void Write_rejected_because_another_owner_took_the_lease_should_be_reported_as_taken()
        {
            AcquireUntilWrite();

            ReplyWriteRejected(new LeaseResource("owner-2", DateTimeOffset.UtcNow, 42));

            SenderProbe.ExpectMsg<LeaseActor.LeaseTaken>();
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Write_rejected_because_the_lease_was_deleted_should_create_it_with_index_zero()
        {
            // The expired lease we tried to take over was deleted before our write arrived
            Acquire();
            ExpectRead();
            ReplyToRead(new LeaseResource("crashed-owner", ExpiredTime, 5));
            ExpectWrite(5);

            ReplyWriteRejected(null);

            ExpectWrite(0);
            SenderProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Granting.Instance);
            Assert.Equal(0, AwaitStateData<LeaseActor.OperationInProgress>().Index);

            ReplyWriteApplied(41);

            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            AwaitState(LeaseActor.Granted.Instance);
        }

        [Fact]
        public void Write_that_took_more_than_half_the_heartbeat_timeout_should_be_reported_as_a_timeout()
        {
            // The written time is already old when the answer arrives, so the lease may expire for the others too soon
            AcquireUntilWrite();
            var tooLongAgo = DateTime.UtcNow - Settings.TimeoutSettings.HeartbeatTimeout;
            Lease.SetState(LeaseActor.Granting.Instance, new LeaseActor.OperationInProgress(SenderProbe.Ref, 0, _ => { }, tooLongAgo));

            ReplyWriteApplied(41);

            Assert.IsType<LeaseTimeoutException>(SenderProbe.ExpectMsg<Status.Failure>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Write_failure_should_be_reported_and_the_next_acquire_should_read_again()
        {
            var failure = new LeaseException("RavenDB is down");
            AcquireUntilWrite();

            WriteProbe.Reply(new Status.Failure(failure));

            Assert.Same(failure, SenderProbe.ExpectMsg<Status.Failure>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            Acquire();
            ExpectRead();
        }

        [Fact]
        public void Acquire_while_granting_should_be_ignored()
        {
            var secondUser = CreateTestProbe();
            AcquireUntilWrite();

            Lease.Tell(new LeaseActor.Acquire(), secondUser.Ref);

            secondUser.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Granting.Instance);
            ReplyWriteApplied(41);
            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
        }

        [Fact]
        public void Release_while_granting_should_be_rejected()
        {
            AcquireUntilWrite();

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);

            SenderProbe.ExpectMsg<LeaseActor.InvalidReleaseRequest>();
            AwaitState(LeaseActor.Granting.Instance);
        }

        #endregion

        #region Granted

        // What the lease lost callback received; a probe can't receive null, so the cause is wrapped
        private sealed record LostCall(Exception? Cause);

        private Action<Exception?> LostCallbackTo(Akka.TestKit.TestProbe probe)
            => cause => probe.Ref.Tell(new LostCall(cause));

        [Fact]
        public void Granted_lease_should_heartbeat_with_its_index()
        {
            AcquireUntilGranted(41);

            ExpectWrite(41);
            Assert.True(Granted.Value);
        }

        [Fact]
        public void Applied_heartbeat_should_keep_the_new_index_and_schedule_the_next_one()
        {
            AcquireUntilGranted(41);
            ExpectWrite(41);

            ReplyWriteApplied(47);

            ExpectWrite(47);
            Assert.Equal(LeaseActor.Granted.Instance, Lease.StateName);
        }

        [Fact]
        public void Heartbeat_rejected_with_our_own_lease_should_continue_with_its_index()
        {
            // Our previous heartbeat was applied but its answer timed out, so this one used an old index
            var lost = CreateTestProbe();
            AcquireUntilGranted(41, LostCallbackTo(lost));
            ExpectWrite(41);
            var ourLease = new LeaseResource(OwnerName, DateTimeOffset.UtcNow - TimeSpan.FromSeconds(3), 47);

            ReplyWriteRejected(ourLease);

            ExpectWrite(47);
            var data = AwaitStateData<LeaseActor.GrantedIndex>();
            Assert.Equal(ourLease.Time.UtcDateTime, data.LastSuccessfulHeartbeat);
            Assert.True(Granted.Value);
            lost.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public void Heartbeat_rejected_because_another_owner_took_the_lease_should_lose_it()
        {
            var lost = CreateTestProbe();
            AcquireUntilGranted(41, LostCallbackTo(lost));
            ExpectWrite(41);

            ReplyWriteRejected(new LeaseResource("owner-2", DateTimeOffset.UtcNow, 47));

            Assert.Null(lost.ExpectMsg<LostCall>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
            Assert.False(Granted.Value);
            // The heartbeat timer is cancelled
            WriteProbe.ExpectNoMsg(TimeSpan.FromSeconds(1.5));
        }

        [Fact]
        public void Heartbeat_rejected_because_the_lease_was_deleted_should_lose_it()
        {
            var lost = CreateTestProbe();
            AcquireUntilGranted(41, LostCallbackTo(lost));
            ExpectWrite(41);

            ReplyWriteRejected(null);

            Assert.Null(lost.ExpectMsg<LostCall>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Heartbeat_failure_should_be_retried_while_the_lease_is_still_valid()
        {
            var lost = CreateTestProbe();
            AcquireUntilGranted(41, LostCallbackTo(lost));
            ExpectWrite(41);

            WriteProbe.Reply(new Status.Failure(new LeaseTimeoutException("RavenDB is slow")));

            ExpectWrite(41);
            Assert.Equal(LeaseActor.Granted.Instance, Lease.StateName);
            Assert.True(Granted.Value);
            lost.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public void Heartbeat_failure_after_the_retry_window_should_lose_the_lease_with_the_cause()
        {
            var lost = CreateTestProbe();
            var failure = new LeaseTimeoutException("RavenDB is down");
            AcquireUntilGranted(41);
            // The last successful heartbeat was so long ago that the others may soon take the lease
            var tooLongAgo = DateTime.UtcNow - Settings.TimeoutSettings.HeartbeatTimeout;
            Lease.SetState(LeaseActor.Granted.Instance, new LeaseActor.GrantedIndex(41, LostCallbackTo(lost), tooLongAgo));
            ExpectWrite(41);

            WriteProbe.Reply(new Status.Failure(failure));

            Assert.Same(failure, lost.ExpectMsg<LostCall>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Release_should_delete_the_lease_with_its_index()
        {
            AcquireUntilGranted(41);

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);

            ExpectDelete(41);
            AwaitState(LeaseActor.Releasing.Instance);
            var data = AwaitStateData<LeaseActor.OperationInProgress>();
            Assert.Equal(41, data.Index);
            Assert.Equal(SenderProbe.Ref, data.ReplyTo);
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Released_lease_should_stop_heartbeating()
        {
            AcquireUntilGranted(41);

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);

            ExpectDelete(41);
            WriteProbe.ExpectNoMsg(TimeSpan.FromSeconds(1.5));
        }

        [Fact]
        public void Release_during_a_heartbeat_should_wait_for_it_and_delete_with_its_new_index()
        {
            AcquireUntilGranted(41);
            ExpectWrite(41);

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);

            DeleteProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(200));
            ReplyWriteApplied(47);
            ExpectDelete(47);
            AwaitState(LeaseActor.Releasing.Instance);
            Assert.Equal(SenderProbe.Ref, AwaitStateData<LeaseActor.OperationInProgress>().ReplyTo);
        }

        [Fact]
        public void Release_during_a_heartbeat_that_loses_the_lease_should_be_answered_without_deleting()
        {
            var lost = CreateTestProbe();
            AcquireUntilGranted(41, LostCallbackTo(lost));
            ExpectWrite(41);

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);
            ReplyWriteRejected(new LeaseResource("owner-2", DateTimeOffset.UtcNow, 47));

            lost.ExpectMsg<LostCall>();
            SenderProbe.ExpectMsg<LeaseActor.InvalidReleaseRequest>();
            DeleteProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(200));
            AwaitState(LeaseActor.Idle.Instance);
        }

        [Fact]
        public void Release_during_a_failed_heartbeat_should_delete_with_the_last_index()
        {
            AcquireUntilGranted(41);
            ExpectWrite(41);

            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);
            WriteProbe.Reply(new Status.Failure(new LeaseTimeoutException("RavenDB is slow")));

            ExpectDelete(41);
            AwaitState(LeaseActor.Releasing.Instance);
            // The failure is the heartbeat's: the release is not failed, and the retried heartbeat is cancelled
            SenderProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(200));
            WriteProbe.ExpectNoMsg(TimeSpan.FromSeconds(1.5));
        }

        [Fact]
        public void Acquire_while_granted_should_answer_at_once_and_keep_the_new_callback()
        {
            AcquireUntilGranted(41);
            Action<Exception?> newCallback = _ => { };

            Acquire(newCallback);

            SenderProbe.ExpectMsg<LeaseActor.LeaseAcquired>();
            ReadProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            Assert.Same(newCallback, AwaitStateData<LeaseActor.GrantedIndex>().LeaseLostCallback);
            Assert.Equal(LeaseActor.Granted.Instance, Lease.StateName);
        }

        #endregion

        #region Releasing

        // Acquire the lease with index 41 and release it: the actor is in Releasing, waiting for the delete
        private void ReleaseUntilDelete()
        {
            AcquireUntilGranted(41);
            Lease.Tell(LeaseActor.Release.Instance, SenderProbe.Ref);
            ExpectDelete(41);
        }

        [Fact]
        public void Deleted_lease_should_be_reported_as_released()
        {
            ReleaseUntilDelete();

            DeleteProbe.Reply(true);

            SenderProbe.ExpectMsg<LeaseActor.LeaseReleased>();
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.LeaseDeleted>();
            Assert.False(Granted.Value);
        }

        [Fact]
        public void Acquire_after_a_release_should_create_the_lease_without_reading()
        {
            ReleaseUntilDelete();
            DeleteProbe.Reply(true);
            SenderProbe.ExpectMsg<LeaseActor.LeaseReleased>();

            Acquire();

            ExpectWrite(0);
            ReadProbe.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public void Lease_changed_before_the_delete_should_still_be_reported_as_released()
        {
            // The delete used an old index (e.g. another owner took the expired lease), so nothing was deleted
            ReleaseUntilDelete();

            DeleteProbe.Reply(false);

            SenderProbe.ExpectMsg<LeaseActor.LeaseReleased>();
            AwaitState(LeaseActor.Idle.Instance);
            AwaitStateData<LeaseActor.ReadRequired>();
        }

        [Fact]
        public void Delete_failure_should_be_reported_and_the_next_acquire_should_read_again()
        {
            var failure = new LeaseException("RavenDB is down");
            ReleaseUntilDelete();

            DeleteProbe.Reply(new Status.Failure(failure));

            Assert.Same(failure, SenderProbe.ExpectMsg<Status.Failure>().Cause);
            AwaitState(LeaseActor.Idle.Instance);
            Acquire();
            ExpectRead();
        }

        [Fact]
        public void Acquire_while_releasing_should_be_ignored()
        {
            var secondUser = CreateTestProbe();
            ReleaseUntilDelete();

            Lease.Tell(new LeaseActor.Acquire(), secondUser.Ref);

            secondUser.ExpectNoMsg(TimeSpan.FromMilliseconds(100));
            AwaitState(LeaseActor.Releasing.Instance);
            DeleteProbe.Reply(true);
            SenderProbe.ExpectMsg<LeaseActor.LeaseReleased>();
        }

        [Fact]
        public void Release_while_releasing_should_be_rejected()
        {
            var secondUser = CreateTestProbe();
            ReleaseUntilDelete();

            Lease.Tell(LeaseActor.Release.Instance, secondUser.Ref);

            secondUser.ExpectMsg<LeaseActor.InvalidReleaseRequest>();
            AwaitState(LeaseActor.Releasing.Instance);
        }

        #endregion
    }
}

using Akka.Actor;
using Akka.Discovery.RavenDb.Types;
using Akka.Event;
using Akka.TestKit;
using Akka.TestKit.Xunit2;
using Raven.Client.Documents;
using Raven.Client.ServerWide.Operations;

namespace Akka.Discovery.RavenDb.Tests
{
    /// <summary>
    /// The heartbeat actor against the embedded RavenDB, with a short heartbeat interval.
    /// </summary>
    public class HeartbeatActorSpec : RavenDbTestBase
    {
        private const string Id = "akka/discovery/shop/node-1:8558";
        private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
        private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(10);

        // Registers the node like the guardian does, then starts the heartbeat actor
        private static async Task<IActorRef> StartAsync(ActorSystem system, IDocumentStore store)
        {
            var settings = CreateSettings(store, $"""
                service-name = "shop"
                public-hostname = "node-1"
                ttl-heartbeat-interval = {Interval.TotalMilliseconds}ms
                operation-timeout = 2s
                """);
            var client = new RavenDbDiscoveryClient(store, settings, NoLogger.Instance);
            await client.GetOrCreateAsync(CancellationToken.None);

            return system.ActorOf(HeartbeatActor.Props(settings, client));
        }

        private static async Task<DateTimeOffset?> GetLastUpdateAsync(IDocumentStore store)
        {
            using var session = store.OpenAsyncSession();
            return (await session.LoadAsync<DiscoveryMember>(Id))?.LastUpdate;
        }

        // Polls RavenDB until the document exists with a last update after the given time
        private static async Task<DateTimeOffset> WaitForRefreshAfterAsync(IDocumentStore store, DateTimeOffset after)
        {
            var deadline = DateTime.UtcNow + WaitTimeout;
            while (DateTime.UtcNow < deadline)
            {
                var lastUpdate = await GetLastUpdateAsync(store);
                if (lastUpdate > after)
                    return lastUpdate.Value;

                await Task.Delay(100);
            }

            throw new TimeoutException($"The document was not refreshed after {after:O} within {WaitTimeout}");
        }

        [Fact]
        public async Task Heartbeat_should_refresh_the_document_every_interval()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("heartbeat-spec");
            await StartAsync(system, store);
            var registered = (await GetLastUpdateAsync(store))!.Value;

            var first = await WaitForRefreshAfterAsync(store, registered);
            var second = await WaitForRefreshAfterAsync(store, first);

            Assert.True(second > first);
        }

        [Fact]
        public async Task Heartbeat_should_create_a_deleted_document_again()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("heartbeat-spec");
            await StartAsync(system, store);

            var deletedAt = DateTimeOffset.UtcNow;
            using (var session = store.OpenAsyncSession())
            {
                session.Delete(Id);
                await session.SaveChangesAsync();
            }

            await WaitForRefreshAfterAsync(store, deletedAt);
        }

        [Fact]
        public async Task Heartbeat_should_keep_running_after_a_failed_refresh()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("heartbeat-spec");
            await StartAsync(system, store);
            var probe = new TestProbe(system, new XunitAssertions());
            system.EventStream.Subscribe(probe.Ref, typeof(Warning));

            // While the database is disabled every refresh fails
            await store.Maintenance.Server.SendAsync(new ToggleDatabasesStateOperation(store.Database, disable: true));
            var warning = await probe.FishForMessageAsync<Warning>(
                w => w.Message.ToString()!.StartsWith("Failed to refresh the discovery document"), WaitTimeout);
            Assert.NotNull(warning.Cause);

            var enabledAt = DateTimeOffset.UtcNow;
            await store.Maintenance.Server.SendAsync(new ToggleDatabasesStateOperation(store.Database, disable: false));

            await WaitForRefreshAfterAsync(store, enabledAt);
        }

        [Fact]
        public async Task Stopped_actor_should_not_refresh_the_document()
        {
            using var store = NewDatabase();
            using var system = ActorSystem.Create("heartbeat-spec");
            var heartbeat = await StartAsync(system, store);
            var registered = (await GetLastUpdateAsync(store))!.Value;
            await WaitForRefreshAfterAsync(store, registered);

            await heartbeat.GracefulStop(WaitTimeout);
            var stoppedAt = (await GetLastUpdateAsync(store))!.Value;
            await Task.Delay(Interval * 3);

            Assert.Equal(stoppedAt, await GetLastUpdateAsync(store));
        }
    }
}

using System.Net;
using System.Net.Sockets;
using Akka.Actor;
using Akka.Configuration;
using Raven.Client.Exceptions.Database;

namespace Akka.Persistence.RavenDb.Tests
{
    public class RavenDbHealthCheckSpec : IClassFixture<RavenDbFixture>
    {
        public enum Plugin
        {
            Journal,
            SnapshotStore
        }

        private const string JournalId = "akka.persistence.journal.ravendb";
        private const string SnapshotStoreId = "akka.persistence.snapshot-store.ravendb";
        private const string ClosedPortUrl = "http://127.0.0.1:1";

        [Theory]
        [InlineData(Plugin.Journal)]
        [InlineData(Plugin.SnapshotStore)]
        public async Task Should_report_healthy_when_database_is_available(Plugin plugin)
        {
            var databaseName = NewDatabaseName();
            try
            {
                // A generous timeout: the first probe of a new store also waits for the client's first topology update,
                // which can take longer than the default while other specs load the shared test server
                var config = CreateConfig(RavenDbFixture.Urls[0], databaseName, autoInitialize: true, healthCheckTimeout: "30s");
                var result = await CheckHealthAsync(plugin, config);

                Assert.True(result.Status == PersistenceHealthStatus.Healthy, $"{result.Status}: {result.Description} {result.Exception}");
                Assert.Equal($"RavenDB database '{databaseName}' is available", result.Description);
                Assert.Null(result.Exception);
            }
            finally
            {
                TestDriverExtension.DeleteDatabase(databaseName);
            }
        }

        [Theory]
        [InlineData(Plugin.Journal)]
        [InlineData(Plugin.SnapshotStore)]
        public async Task Should_report_unhealthy_when_server_is_unreachable(Plugin plugin)
        {
            var databaseName = NewDatabaseName();

            var result = await CheckHealthAsync(plugin, CreateConfig(ClosedPortUrl, databaseName, autoInitialize: false));

            Assert.Equal(PersistenceHealthStatus.Unhealthy, result.Status);
            Assert.Equal($"RavenDB database '{databaseName}' is unavailable", result.Description);
            Assert.NotNull(result.Exception);
        }

        [Theory]
        [InlineData(Plugin.Journal)]
        [InlineData(Plugin.SnapshotStore)]
        public async Task Should_report_unhealthy_when_database_does_not_exist(Plugin plugin)
        {
            var databaseName = NewDatabaseName();

            var result = await CheckHealthAsync(plugin, CreateConfig(RavenDbFixture.Urls[0], databaseName, autoInitialize: false));

            Assert.Equal(PersistenceHealthStatus.Unhealthy, result.Status);
            Assert.Equal($"RavenDB database '{databaseName}' is unavailable", result.Description);
            Assert.IsType<DatabaseDoesNotExistException>(result.Exception);
        }

        [Theory]
        [InlineData(Plugin.Journal)]
        [InlineData(Plugin.SnapshotStore)]
        public async Task Should_report_unhealthy_when_server_does_not_answer(Plugin plugin)
        {
            // Accepts TCP connections but never answers the HTTP request
            var silentServer = new TcpListener(IPAddress.Loopback, 0);
            silentServer.Start();
            try
            {
                var url = $"http://127.0.0.1:{((IPEndPoint)silentServer.LocalEndpoint).Port}";
                var config = CreateConfig(url, NewDatabaseName(), autoInitialize: false, healthCheckTimeout: "500ms");

                var result = await CheckHealthAsync(plugin, config);

                // The client's first request (topology) ignores the token and ends with its own timeout,
                // so the failure is not always our cancellation
                Assert.Equal(PersistenceHealthStatus.Unhealthy, result.Status);
                Assert.NotNull(result.Exception);
            }
            finally
            {
                silentServer.Stop();
            }
        }

        private static async Task<PersistenceHealthCheckResult> CheckHealthAsync(Plugin plugin, Config config)
        {
            var system = ActorSystem.Create(nameof(RavenDbHealthCheckSpec), config);
            try
            {
                var persistence = Persistence.Instance.Apply(system);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

                // The plugin answers "initializing" until its startup completes, so ask again until it's done
                while (true)
                {
                    var result = plugin == Plugin.Journal
                        ? await persistence.CheckJournalHealthAsync(JournalId, cts.Token)
                        : await persistence.CheckSnapshotStoreHealthAsync(SnapshotStoreId, cts.Token);

                    if (result.Description?.Contains("is still initializing") != true)
                        return result;

                    await Task.Delay(TimeSpan.FromMilliseconds(100), cts.Token);
                }
            }
            finally
            {
                await system.Terminate();
            }
        }

        private static string NewDatabaseName() => $"{nameof(RavenDbHealthCheckSpec)}_{Guid.NewGuid():N}";

        private static Config CreateConfig(string url, string databaseName, bool autoInitialize, string healthCheckTimeout = "5s")
        {
            var pluginConfig = $$"""
                                 name = "{{databaseName}}"
                                 urls = ["{{url}}"]
                                 auto-initialize = {{(autoInitialize ? "on" : "off")}}
                                 health-check-timeout = {{healthCheckTimeout}}
                                 """;

            return ConfigurationFactory.ParseString($$"""
                                                      akka.persistence.journal.plugin = "{{JournalId}}"
                                                      akka.persistence.snapshot-store.plugin = "{{SnapshotStoreId}}"
                                                      {{JournalId}} { {{pluginConfig}} }
                                                      {{SnapshotStoreId}} { {{pluginConfig}} }
                                                      """)
                .WithFallback(RavenDbPersistence.DefaultConfiguration());
        }
    }
}

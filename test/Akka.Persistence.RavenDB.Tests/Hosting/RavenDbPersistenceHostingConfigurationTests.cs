using Akka.Actor;
using Akka.Hosting;
using Akka.Persistence.Hosting;
using Akka.Persistence.Journal;
using Akka.Persistence.RavenDb.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Raven.Client.Http;
using System.Security.Cryptography.X509Certificates;
using Akka.Configuration;

namespace Akka.Persistence.RavenDb.Tests.Hosting
{
    public class RavenDbPersistenceHostingConfigurationTests : IClassFixture<RavenDbFixture>
    {
        private string _databaseName = $"{nameof(RavenDbPersistenceHostingConfigurationTests)}_db";
        private string _actorSystemName = $"{nameof(RavenDbPersistenceHostingConfigurationTests)}ActorSystem";

        [Fact]
        public async Task RavenDbBasicPersistence()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            urls: new []{ "http://localhost:8080"},
                            databaseName: _databaseName,
                            modifyDocumentConventions: conventions =>
                            {
                                conventions.SaveEnumsAsIntegers = false;
                                conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
                                conventions.HttpVersion = new Version(2, 0);
                            },
                            mode: PersistenceMode.Journal);
                        builder.WithRavenDbPersistence(
                            urls: new[] { "http://localhost:8081/" },
                            databaseName: _databaseName,
                            mode: PersistenceMode.SnapshotStore);
                    });
                }).Build();

            var actorSystem = host.Services.GetRequiredService<ActorSystem>();
            var persistence = RavenDbPersistence.Get(actorSystem);
            
            var journalStore = new RavenDbStore(persistence.JournalConfiguration);
            Assert.Null(journalStore.Instance.Certificate);
            Assert.False(journalStore.Instance.Conventions.SaveEnumsAsIntegers);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, journalStore.Instance.Conventions.LoadBalanceBehavior);
            Assert.Equal(new Version(2, 0), journalStore.Instance.Conventions.HttpVersion);
        }

        [Fact]
        public async Task RavenDbPersistenceWithCertificateInstance()
        {
            var journalCert = X509CertificateLoader.LoadPkcs12FromFile(TestDriverExtension.CertificatePath, TestDriverExtension.CertificatePassword);
            var snapshotCert = X509CertificateLoader.LoadPkcs12FromFile(TestDriverExtension.CertificatePath, TestDriverExtension.CertificatePassword);
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            urls: new[] { "https://localhost:8080" },
                            databaseName: _databaseName,
                            certificate: journalCert,
                            modifyDocumentConventions: conventions =>
                            {
                                conventions.SaveEnumsAsIntegers = false;
                                conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
                                conventions.HttpVersion = new Version(2, 0);
                            },
                            mode: PersistenceMode.Journal);
                        builder.WithRavenDbPersistence(
                            urls: new[] { "https://localhost:8081/" },
                            databaseName: _databaseName,
                            certificate: snapshotCert,
                            modifyDocumentConventions: conventions =>
                            {
                                conventions.DisableTopologyCache = true;
                                conventions.HttpVersion = new Version(1, 0);
                            },
                            mode: PersistenceMode.SnapshotStore);
                    });
                }).Build();

            var actorSystem = host.Services.GetRequiredService<ActorSystem>();
            var persistence = RavenDbPersistence.Get(actorSystem);

            var journalStore = new RavenDbStore(persistence.JournalConfiguration);
            Assert.NotNull(journalStore.Instance.Certificate);
            Assert.Equal(journalCert, journalStore.Instance.Certificate);
            Assert.False(journalStore.Instance.Conventions.SaveEnumsAsIntegers);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, journalStore.Instance.Conventions.LoadBalanceBehavior);
            Assert.Equal(new Version(2, 0), journalStore.Instance.Conventions.HttpVersion);

            var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration);
            Assert.NotNull(snapshotStore.Instance.Certificate);
            Assert.Equal(snapshotCert, snapshotStore.Instance.Certificate);
            Assert.True(snapshotStore.Instance.Conventions.DisableTopologyCache);
            Assert.Equal(new Version(1, 0), snapshotStore.Instance.Conventions.HttpVersion);
        }

        [Fact]
        public async Task RavenDbPersistenceWithCertificatePath()
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(TestDriverExtension.CertificatePath, TestDriverExtension.CertificatePassword);
            
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            urls: new[] { "https://localhost:8080" },
                            databaseName: _databaseName,
                            certificatePath: TestDriverExtension.CertificatePath,
                            certificatePassword: TestDriverExtension.CertificatePassword,
                            modifyDocumentConventions: conventions =>
                            {
                                conventions.SaveEnumsAsIntegers = false;
                                conventions.LoadBalanceBehavior = LoadBalanceBehavior.UseSessionContext;
                                conventions.HttpVersion = new Version(2, 0);
                            },
                            mode: PersistenceMode.Both);
                    });
                }).Build();

            var actorSystem = host.Services.GetRequiredService<ActorSystem>();
            var persistence = RavenDbPersistence.Get(actorSystem);

            var journalStore = new RavenDbStore(persistence.JournalConfiguration);
            Assert.NotNull(journalStore.Instance.Certificate);
            Assert.Equal(cert, journalStore.Instance.Certificate);
            Assert.False(journalStore.Instance.Conventions.SaveEnumsAsIntegers);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, journalStore.Instance.Conventions.LoadBalanceBehavior);
            Assert.Equal(new Version(2, 0), journalStore.Instance.Conventions.HttpVersion);

            var snapshotStore = new RavenDbStore(persistence.SnapshotConfiguration);
            Assert.NotNull(snapshotStore.Instance.Certificate);
            Assert.Equal(cert, snapshotStore.Instance.Certificate);
            Assert.False(snapshotStore.Instance.Conventions.SaveEnumsAsIntegers);
            Assert.Equal(LoadBalanceBehavior.UseSessionContext, snapshotStore.Instance.Conventions.LoadBalanceBehavior);
            Assert.Equal(new Version(2, 0), snapshotStore.Instance.Conventions.HttpVersion);
        }

        [Fact]
        public async Task RavenDbPersistenceWithBothCertificatePathAndInstanceShouldThrow()
        {
            var cert = X509CertificateLoader.LoadPkcs12FromFile(TestDriverExtension.CertificatePath, TestDriverExtension.CertificatePassword);

            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(new RavenDbJournalOptions()
                        {
                            Urls = new[] { "https://localhost:8080" },
                            Name = _databaseName,
                            CertificatePath = TestDriverExtension.CertificatePath,
                            Certificate = cert
                        });
                    });
                }).Build();

            var error = await Assert.ThrowsAsync<ConfigurationException>(async () => host.Services.GetRequiredService<ActorSystem>());
            Assert.Contains("one must be provided", error.Message);
        }

        [Fact]
        public async Task RavenDbPersistenceAppliesEventAdaptersFromJournalBuilder()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            urls: ["http://localhost:8080"],
                            databaseName: _databaseName,
                            mode: PersistenceMode.Journal,
                            journalBuilder: journal => journal.AddWriteEventAdapter<TaggingEventAdapter>("tagger", [typeof(AdaptedEvent)]),
                            autoInitialize: false);
                    });
                }).Build();

            await AssertTaggingEventAdapterIsApplied(host.Services.GetRequiredService<ActorSystem>());
        }

        [Fact]
        public async Task RavenDbPersistenceWithOptionsAppliesEventAdaptersFromJournalBuilder()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            journalOptions: new RavenDbJournalOptions
                            {
                                Urls = ["http://localhost:8080"],
                                Name = _databaseName,
                                AutoInitialize = false
                            },
                            journalBuilder: journal => journal.AddWriteEventAdapter<TaggingEventAdapter>("tagger", [typeof(AdaptedEvent)]));
                    });
                }).Build();

            await AssertTaggingEventAdapterIsApplied(host.Services.GetRequiredService<ActorSystem>());
        }

        [Fact]
        public async Task RavenDbPersistenceRegistersHealthChecksFromJournalAndSnapshotBuilders()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            urls: ["http://localhost:8080"],
                            databaseName: _databaseName,
                            journalBuilder: journal => journal.WithHealthCheck(),
                            autoInitialize: false,
                            snapshotBuilder: snapshot => snapshot.WithHealthCheck());
                    });
                }).Build();

            await AssertHealthChecksAreRegistered(host, "journal", "snapshot-store");
        }

        [Fact]
        public async Task RavenDbPersistenceWithOptionsRegistersHealthCheckFromSnapshotBuilder()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            snapshotOptions: new RavenDbSnapshotOptions
                            {
                                Urls = ["http://localhost:8080"],
                                Name = _databaseName,
                                AutoInitialize = false
                            },
                            snapshotBuilder: snapshot => snapshot.WithHealthCheck());
                    });
                }).Build();

            await AssertHealthChecksAreRegistered(host, "snapshot-store");
        }

        [Fact]
        public async Task RavenDbPersistenceWithConfiguratorsRegistersHealthChecksFromJournalAndSnapshotBuilders()
        {
            using var host = new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka(_actorSystemName, (builder, provider) =>
                    {
                        builder.WithRavenDbPersistence(
                            journal =>
                            {
                                journal.Urls = ["http://localhost:8080"];
                                journal.Name = _databaseName;
                                journal.AutoInitialize = false;
                            },
                            snapshot =>
                            {
                                snapshot.Urls = ["http://localhost:8080"];
                                snapshot.Name = _databaseName;
                                snapshot.AutoInitialize = false;
                            },
                            journalBuilder: journal => journal.WithHealthCheck(),
                            snapshotBuilder: snapshot => snapshot.WithHealthCheck());
                    });
                }).Build();

            await AssertHealthChecksAreRegistered(host, "journal", "snapshot-store");
        }

        [Fact]
        public void RavenDbPersistenceWithSnapshotBuilderInJournalModeShouldThrow()
        {
            var error = Assert.Throws<Exception>(() => new AkkaConfigurationBuilder(new ServiceCollection(), _actorSystemName)
                .WithRavenDbPersistence(
                    urls: ["http://localhost:8080"],
                    databaseName: _databaseName,
                    mode: PersistenceMode.Journal,
                    snapshotBuilder: snapshot => snapshot.WithHealthCheck()));

            Assert.Contains("snapshotBuilder can only be set", error.Message);
        }

        [Fact]
        public void RavenDbPersistenceKeepsTheSignaturesWithoutSnapshotBuilder()
        {
            // Assemblies compiled against earlier versions bind to these exact signatures
            Type[][] signatures =
            [
                [typeof(AkkaConfigurationBuilder), typeof(string[]), typeof(string), typeof(string), typeof(string), typeof(Action<Raven.Client.Documents.Conventions.DocumentConventions>),
                    typeof(PersistenceMode), typeof(Action<AkkaPersistenceJournalBuilder>), typeof(bool), typeof(string), typeof(bool)],
                [typeof(AkkaConfigurationBuilder), typeof(string[]), typeof(string), typeof(X509Certificate2), typeof(Action<Raven.Client.Documents.Conventions.DocumentConventions>),
                    typeof(PersistenceMode), typeof(Action<AkkaPersistenceJournalBuilder>), typeof(bool), typeof(string), typeof(bool)],
                [typeof(AkkaConfigurationBuilder), typeof(string[]), typeof(string), typeof(Action<Raven.Client.Documents.Conventions.DocumentConventions>),
                    typeof(PersistenceMode), typeof(Action<AkkaPersistenceJournalBuilder>), typeof(bool), typeof(string), typeof(bool)],
                [typeof(AkkaConfigurationBuilder), typeof(RavenDbJournalOptions), typeof(RavenDbSnapshotOptions), typeof(Action<AkkaPersistenceJournalBuilder>)],
                [typeof(AkkaConfigurationBuilder), typeof(Action<RavenDbJournalOptions>), typeof(Action<RavenDbSnapshotOptions>), typeof(bool)]
            ];

            foreach (var signature in signatures)
            {
                var method = typeof(AkkaPersistenceRavenDbHostingExtensions).GetMethod(nameof(AkkaPersistenceRavenDbHostingExtensions.WithRavenDbPersistence), signature);
                Assert.True(method is not null, $"Missing WithRavenDbPersistence({string.Join(", ", signature.Select(t => t.Name))})");
            }
        }

        private static async Task AssertHealthChecksAreRegistered(IHost host, params string[] expectedTags)
        {
            var actorSystem = host.Services.GetRequiredService<ActorSystem>();
            try
            {
                // Akka.Hosting copies its health checks into the ASP.NET health check registrations
                var registrations = host.Services.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations
                    .Where(r => r.Tags.Contains("persistence"))
                    .ToList();

                Assert.Equal(expectedTags.Length, registrations.Count);
                foreach (var tag in expectedTags)
                    Assert.Single(registrations, r => r.Tags.Contains(tag));
            }
            finally
            {
                await actorSystem.Terminate();
            }
        }

        private static async Task AssertTaggingEventAdapterIsApplied(ActorSystem actorSystem)
        {
            try
            {
                // Ask Akka which adapter the journal will use for this event type
                var adapter = Persistence.Instance.Apply(actorSystem).AdaptersFor("akka.persistence.journal.ravendb").Get(typeof(AdaptedEvent));

                var tagged = Assert.IsType<Tagged>(adapter.ToJournal(new AdaptedEvent()));
                Assert.Equal(TaggingEventAdapter.Tag, Assert.Single(tagged.Tags));
            }
            finally
            {
                await actorSystem.Terminate();
            }
        }

        public sealed record AdaptedEvent;

        public sealed class TaggingEventAdapter : IWriteEventAdapter
        {
            public const string Tag = "hosting-adapter";

            public string Manifest(object evt) => string.Empty;

            public object ToJournal(object evt) => new Tagged(evt, new[] { Tag });
        }
    }
}

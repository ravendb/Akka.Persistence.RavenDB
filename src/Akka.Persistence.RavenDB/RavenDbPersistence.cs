using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.RavenDb.Journal;
using Akka.Persistence.RavenDb.Journal.Types;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Database;
using Raven.Client.ServerWide.Commands;
using Raven.Client.ServerWide.Operations;
using Sparrow.Json;

namespace Akka.Persistence.RavenDb
{
    public class RavenDbStore : IDisposable
    {
        public readonly RavenDbConfiguration Configuration;
        public DocumentStore Instance => _instance.Value;
        private readonly Lazy<DocumentStore> _instance;

        // False for the store of the actor system, which is disposed when the actor system terminates
        private readonly bool _ownsStore = true;

        public RavenDbStore(RavenDbConfiguration configuration)
        {
            Configuration = configuration;
            _instance = new Lazy<DocumentStore>(() => CreateStore(Configuration));
        }

        /// <summary>
        /// Uses the store of the actor system (<see cref="RavenDbPersistence.Store"/>) when the connection settings are the journal's, or else creates its own store.
        /// </summary>
        public RavenDbStore(RavenDbConfiguration configuration, ActorSystem system) : this(configuration)
        {
            var persistence = RavenDbPersistence.Get(system);

            // Backward compatibility: a plugin configured with another connection than the journal's keeps its own store
            if (configuration.HasSameConnectionAs(persistence.JournalConfiguration) == false)
                return;

            _ownsStore = false;
            _instance = new Lazy<DocumentStore>(() => persistence.Store);
        }

        internal static DocumentStore CreateStore(RavenDbConfiguration configuration)
        {
            var store = new DocumentStore
            {
                Urls = configuration.Urls,
                Certificate = configuration.Certificate,
                Conventions = configuration.ToDocumentConventions(),
                Database = configuration.Name,
            };
            
            store.Initialize();

            return store;
        }

        private readonly CancellationTokenSource _stopTokenSource = new CancellationTokenSource();

        public void Stop()
        {
            _stopTokenSource.Cancel();
        }

        public CancellationTokenSource GetWriteCancellationTokenSource() => GetWriteCancellationTokenSource(CancellationToken.None);

        // Cancelled when the store stops, the caller cancels, or SaveChangesTimeout elapses
        public CancellationTokenSource GetWriteCancellationTokenSource(CancellationToken cancellationToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopTokenSource.Token, cancellationToken);
            cts.CancelAfter(Configuration.SaveChangesTimeout);
            return cts;
        }

        public CancellationTokenSource GetReadCancellationTokenSource(TimeSpan? timeout = null) => GetReadCancellationTokenSource(timeout, CancellationToken.None);

        // Cancelled when the store stops, the caller cancels, or the optional timeout elapses
        public CancellationTokenSource GetReadCancellationTokenSource(TimeSpan? timeout, CancellationToken cancellationToken)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopTokenSource.Token, cancellationToken);
            if (timeout == null)
                return cts;

            cts.CancelAfter(timeout.Value);
            return cts;
        }

        public async Task<Status> CreateDatabaseAsync()
        {
            using var cts = GetReadCancellationTokenSource();

            var tries = 5;
            while (tries > 0)
            {
                try
                {
                    var record =
                        await Instance.Maintenance.Server.SendAsync(new GetDatabaseRecordOperation(Configuration.Name),
                            token: cts.Token).ConfigureAwait(false);
                    if (record != null)
                        return new Status.Success(NotUsed.Instance);

                    var res = await Instance.Maintenance.Server.SendAsync(new CreateDatabaseOperation(builder =>
                        builder.Regular(Configuration.Name).WithReplicationFactor(1)), cts.Token).ConfigureAwait(false);

                    using (var context = JsonOperationContext.ShortTermSingleUse())
                    {
                        await Instance.GetRequestExecutor(Configuration.Name)
                            .ExecuteAsync(new WaitForRaftIndexCommand(res.RaftCommandIndex), context, token: cts.Token).ConfigureAwait(false);
                    }

                    return new Status.Success(NotUsed.Instance);
                }
                catch (ConcurrencyException e)
                {
                    if (e.Message.Contains("exists") == false)
                    {
                        return new Status.Failure(e);
                    }

                    // The database already exists
                    return new Status.Success(NotUsed.Instance);
                }
                catch (Exception e) when (e is OperationCanceledException || e is TaskCanceledException)
                {
                    return new Status.Success(NotUsed.Instance);
                }
                catch (DatabaseDisabledException e)
                {
                    //will retry on this
                }
                catch (Exception e)
                {
                    return new Status.Failure(e);
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                tries--;
            }

            return new Status.Failure(new Exception($"Failed to create database after 5 tries"));
        }


        public async Task<Status> EnsureIndexesCreatedAsync()
        {
            using var cts = GetReadCancellationTokenSource();

            var startTime = DateTime.Now;
            while (DateTime.Now - TimeSpan.FromSeconds(15) < startTime)
            {
                if (cts.IsCancellationRequested)
                    return new Status.Success(NotUsed.Instance);

                try
                {
                    var db = await Instance.Maintenance.Server.SendAsync(
                        new GetDatabaseRecordOperation(Configuration.Name), cts.Token).ConfigureAwait(false);
                    if (db != null)
                    {
                        var res1 = await Instance.Maintenance.SendAsync(new GetIndexNamesOperation(0, int.MaxValue),
                            cts.Token).ConfigureAwait(false);
                        if (res1.Contains(nameof(EventsByTagAndChangeVector)) &&
                            res1.Contains(nameof(ActorsByChangeVector)))
                        {
                            return new Status.Success(NotUsed.Instance);
                        }

                        await new EventsByTagAndChangeVector().ExecuteAsync(Instance, token: cts.Token).ConfigureAwait(false);
                        await new ActorsByChangeVector().ExecuteAsync(Instance, token: cts.Token).ConfigureAwait(false);

                        return new Status.Success(NotUsed.Instance);
                    }
                }
                catch (Exception e) when (e is OperationCanceledException || e is TaskCanceledException)
                {
                    //TODO stav: is cancelled due to Akka - we don't need the indexes anymore. Or due to timeout - need to return failure
                    return new Status.Success(NotUsed.Instance);
                }
                catch (DatabaseDisabledException e)
                {
                    //database locked, try again
                }
                catch (Exception e)
                {
                    return new Status.Failure(new Exception($"Failed to create indexes.", e));
                }

                await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            }

            return new Status.Failure(new Exception($"Waited too long for indexes to be created."));
        }

        // Probes the database with a cheap request. When it answers, the circuit breaker result is kept,
        // so a breaker opened by failed writes still reports Degraded.
        public async Task<PersistenceHealthCheckResult> CheckHealthAsync(PersistenceHealthCheckResult circuitBreakerResult, CancellationToken cancellationToken)
    {
        using var cts = GetReadCancellationTokenSource(Configuration.HealthCheckTimeout, cancellationToken);
        try
        {
            await Instance.Maintenance.SendAsync(new GetStatisticsOperation(), cts.Token).ConfigureAwait(false);
            return new PersistenceHealthCheckResult(circuitBreakerResult.Status, $"RavenDB database '{Configuration.Name}' is available", Data: circuitBreakerResult.Data);
        }
        catch (Exception e)
        {
            return new PersistenceHealthCheckResult(PersistenceHealthStatus.Unhealthy,
                $"RavenDB database '{Configuration.Name}' is unavailable", e, circuitBreakerResult.Data);
        }
    }

        public string GetEventMetadataId(string persistenceId) => $"{EventsMetadataCollection}/{persistenceId}";

        public string GetEventPrefix(string persistenceId) => $"{EventsCollection}/{persistenceId}/";

        public string GetEventSequenceId(string persistenceId, long sequenceNr)
        {
            if (sequenceNr <= 0)
                sequenceNr = 0;

            return $"{GetEventPrefix(persistenceId)}{sequenceNr.ToLeadingZerosFormat()}";
        }

        public string EventsCollection => Instance.Conventions.FindCollectionName(typeof(Journal.Types.Event));
        public string EventsMetadataCollection => Instance.Conventions.FindCollectionName(typeof(EventMetadata));
        public string SnapshotsCollection => Instance.Conventions.FindCollectionName(typeof(Snapshot.Types.Snapshot));
       
        public void Dispose()
        {
            _stopTokenSource.Cancel();
            _stopTokenSource.Dispose();

            if (_ownsStore)
                Instance?.Dispose();
        }
    }

    public class RavenDbPersistence : IExtension
    {
        public RavenDbJournalConfiguration JournalConfiguration;
        public RavenDbQueryConfiguration QueryConfiguration;
        public RavenDbSnapshotConfiguration SnapshotConfiguration;

        public readonly Akka.Serialization.Serialization Serialization;

        private readonly Lazy<DocumentStore> _store;

        /// <summary>
        /// The document store of the actor system, created on first use from the journal's connection settings and disposed when the actor system terminates.
        /// The journal, the snapshot store and the read journal use it when their connection settings are the journal's.
        /// </summary>
        public DocumentStore Store => _store.Value;

        public RavenDbPersistence(ExtendedActorSystem system)
        {
            if (system == null)
                throw new ArgumentNullException(nameof(system));

            var journalConfig = system.Settings.Config.GetConfig(RavenDbJournalConfiguration.Identifier);
            var queryConfig = system.Settings.Config.GetConfig(RavenDbQueryConfiguration.Identifier);
            var snapshotConfig = system.Settings.Config.GetConfig(RavenDbSnapshotConfiguration.Identifier);

            JournalConfiguration = new RavenDbJournalConfiguration(journalConfig, system);
            SnapshotConfiguration = new RavenDbSnapshotConfiguration(snapshotConfig, system);
            QueryConfiguration = new RavenDbQueryConfiguration(queryConfig);

            Serialization = system.Serialization;

            _store = new Lazy<DocumentStore>(() => RavenDbStore.CreateStore(JournalConfiguration));
            system.RegisterOnTermination(() =>
            {
                if (_store.IsValueCreated)
                    _store.Value.Dispose();
            });
        }

        public static RavenDbPersistence Get(ActorSystem system)
        {
            return system.WithExtension<RavenDbPersistence, RavenDbPersistenceProvider>();
        }

        public static Config DefaultConfiguration()
        {
            return ConfigurationFactory.FromResource<RavenDbPersistence>("Akka.Persistence.RavenDb.reference.conf");
        }
    }
}

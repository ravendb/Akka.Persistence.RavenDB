using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.RavenDb.Journal;
using Akka.Persistence.RavenDb.Journal.Types;
using Akka.RavenDb.Common;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Database;
using Raven.Client.Http;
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

        // False for the shared store, which RavenDbDocumentStore or the application disposes
        private readonly bool _ownsStore = true;

        internal readonly string DatabaseName;

        public RavenDbStore(RavenDbConfiguration configuration)
        {
            Configuration = configuration;
            DatabaseName = configuration.Name;
            _instance = new Lazy<DocumentStore>(() => CreateStore(Configuration));
        }

        /// <summary>
        /// Uses the shared store of the actor system (<see cref="RavenDbDocumentStore"/>) when the plugin configures no connection
        /// of its own (neither <c>urls</c> nor <c>name</c>), or its own database on the server of the shared store; otherwise creates its own store.
        /// </summary>
        /// <exception cref="ConfigurationException">When the shared store cannot be used by the persistence plugin.</exception>
        public RavenDbStore(RavenDbConfiguration configuration, ActorSystem system) : this(configuration)
        {
            var shared = RavenDbDocumentStore.Get(system);
            if (shared.IsConfigured == false)
                return;

            var store = shared.Store;

            if (configuration.SetsConnection)
            {
                // Backward compatibility: a plugin with its own urls and name keeps its own store when it cannot use the shared one
                if (configuration.IsOnServerOf(store) == false || GetSharedStoreError(store) != null)
                    return;
            }
            else
            {
                if (configuration.HasSameConventionsAs(store) == false)
                    throw new ConfigurationException(
                        "A RavenDB persistence plugin without its own urls and name must not set ModifyDocumentConventions, or an http-version or disable-tcp-compression that differs from the shared store");

                if (string.IsNullOrWhiteSpace(store.Database))
                    throw new ConfigurationException("The shared RavenDB store must have a database to be used by the persistence plugin");

                var error = GetSharedStoreError(store);
                if (error != null)
                    throw new ConfigurationException(error);

                DatabaseName = store.Database;
            }

            _ownsStore = false;
            _instance = new Lazy<DocumentStore>(() => store);
        }

        private static readonly Type[] StoredTypes = [typeof(Journal.Types.Event), typeof(EventMetadata), typeof(UniqueActor), typeof(Snapshot.Types.Snapshot)];

        private static string? GetSharedStoreError(DocumentStore store)
        {
            // The journal pins the requests of each persistence id to one node with SessionInfo.SetContext, which works only with this behavior
            if (store.Conventions.LoadBalanceBehavior != LoadBalanceBehavior.UseSessionContext)
                return $"The shared RavenDB store must use {nameof(LoadBalanceBehavior)}.{nameof(LoadBalanceBehavior.UseSessionContext)} to be used by the persistence plugin";

            // The journal writes in cluster-wide transactions, which do not support optimistic concurrency
            if (store.Conventions.OptimisticConcurrencyMode != OptimisticConcurrencyMode.None)
                return "The shared RavenDB store must not use optimistic concurrency to be used by the persistence plugin";

            // The document IDs and indexes of the plugin are built from the collection names, so other names would hide the stored data
            foreach (var type in StoredTypes)
            {
                if (store.Conventions.FindCollectionName(type) != DocumentConventions.DefaultGetCollectionName(type))
                    return $"The shared RavenDB store must use the default collection name for {type.Name} to be used by the persistence plugin";
            }

            return null;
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

        // The store may be the shared store, whose default database is not the plugin's
        internal IAsyncDocumentSession OpenAsyncSession() => Instance.OpenAsyncSession(DatabaseName);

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
                        await Instance.Maintenance.Server.SendAsync(new GetDatabaseRecordOperation(DatabaseName),
                            token: cts.Token).ConfigureAwait(false);
                    if (record != null)
                        return new Status.Success(NotUsed.Instance);

                    var res = await Instance.Maintenance.Server.SendAsync(new CreateDatabaseOperation(builder =>
                        builder.Regular(DatabaseName).WithReplicationFactor(1)), cts.Token).ConfigureAwait(false);

                    using (var context = JsonOperationContext.ShortTermSingleUse())
                    {
                        await Instance.GetRequestExecutor(DatabaseName)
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
                        new GetDatabaseRecordOperation(DatabaseName), cts.Token).ConfigureAwait(false);
                    if (db != null)
                    {
                        var res1 = await Instance.Maintenance.ForDatabase(DatabaseName).SendAsync(new GetIndexNamesOperation(0, int.MaxValue),
                            cts.Token).ConfigureAwait(false);
                        if (res1.Contains(nameof(EventsByTagAndChangeVector)) &&
                            res1.Contains(nameof(ActorsByChangeVector)))
                        {
                            return new Status.Success(NotUsed.Instance);
                        }

                        await new EventsByTagAndChangeVector().ExecuteAsync(Instance, database: DatabaseName, token: cts.Token).ConfigureAwait(false);
                        await new ActorsByChangeVector().ExecuteAsync(Instance, database: DatabaseName, token: cts.Token).ConfigureAwait(false);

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
            await Instance.Maintenance.ForDatabase(DatabaseName).SendAsync(new GetStatisticsOperation(), cts.Token).ConfigureAwait(false);
            return new PersistenceHealthCheckResult(circuitBreakerResult.Status, $"RavenDB database '{DatabaseName}' is available", Data: circuitBreakerResult.Data);
        }
        catch (Exception e)
        {
            return new PersistenceHealthCheckResult(PersistenceHealthStatus.Unhealthy,
                $"RavenDB database '{DatabaseName}' is unavailable", e, circuitBreakerResult.Data);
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

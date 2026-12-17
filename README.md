# Akka.Persistence.RavenDB

Akka.Persistence.RavenDB is a persistence plugin for Akka.NET that integrates RavenDB as a durable storage backend.  
It allows persisting journal events and snapshots of your Akka.NET actors to a RavenDB database.  
Querying is supported through the Akka.Persistence query interface, with RavenDB serving as the underlying storage engine.  

## Configuration

To activate and use the Akka.Persistence.RavenDB plugin, you have the following configuration options:
  * Configure using Akka.Hosting (the easy way)
  * Configure directly in your actor system configuration file using HOCON (the classic way).

Note:  
When configuring the plugin using both Akka.Hosting and HOCON, in cases where parameters overlap,  
the configuration provided via Akka.Hosting take precedence and will override the corresponding HOCON settings.

Also please note that the following options are only supported in Hosting:
 * Passing a certificate instance (instead of path.)
 * Configuring conventions of the RavenDB client for both snapshot and journal stores.

### Configure with `Akka.Hosting`

Using _Akka.Hosting_, you can easily set up the plugin within your application's startup configuration.  
Here is a basic example:  

```csharp
using Akka.Hosting;
using Akka.Persistence;
using Akka.Persistence.Hosting;
using Akka.Persistence.RavenDb.Hosting;

var host = new HostBuilder().ConfigureServices((context, services) => {
    services.AddAkka("my-actor-system-name", (builder, provider) =>
    {
        builder.WithRavenDbPersistence(
            urls: new[] { "http://localhost:8080" },
            databaseName: "AkkaStorage",
            modifyDocumentConventions: conventions => // OPTIONAL
            {
                conventions.DisableTopologyCache = true;
                conventions.HttpVersion = new Version(2, 0);
            });
    });
})
    
var app = host.Build();
app.Run();
```

### Configure with `HOCON`

While both the journal and snapshot-store have the same configuration keys, they reside in separate scopes.  
So when configuring using _HOCON_, the settings for the journal and snapshot-store must be provided separately.  
For example, properties `urls` and `name` can have the same values for both stores, but they still need to be defined distinctly within their respective sections.

```hocon
akka.persistence {
    # Setup the RavenDB journal store:
    journal {
        plugin = "akka.persistence.journal.ravendb"
        ravendb {
            # Qualified type name of the RavenDB persistence journal actor
            class = "Akka.Persistence.RavenDb.Journal.RavenDbJournal, Akka.Persistence.RavenDb" 

            # Dispatcher used to drive journal actor
            plugin-dispatcher = "akka.actor.default-dispatcher"

            # URLs to the RavenDB cluster
            urls = ["http://localhost:8080"]
            
            # Database name where journal events will be stored
            name = "AkkaStorage"
            
            # Create the database if it doesn't exist
            auto-initialize = false

            # Location of a client certificate to access a secure RavenDB database.
            # If a password is required, it should be stored in the `RAVEN_CERTIFICATE_PASSWORD` env variable. (Using hosting will store it automatically.)
            #certificate-path = "\\path\\to\\cert.pfx"

            # Name of a shared store (see Shared document stores) to use instead of the connection above.
            # When set, urls, name, certificate-path, http-version and disable-tcp-compression are not used.
            #store-name = ""

            # Timeout for 'save' requests sent to RavenDB, such as writing or deleting
            # as opposed to stream operations which may take longer and have a different timeout (12h).
            # Client will fail requests that take longer than this.
            # default: 30s
            #save-changes-timeout = 30s

            # Timeout for the health check request sent to RavenDB.
            # The journal reports Unhealthy if the database does not respond within this time.
            # default: 5s
            #health-check-timeout = 5s

            # Http version for the RavenDB client to use in communication with the server
            # default: 2.0
            #http-version = "2.0"

            # Determines whether to compress the data sent in the client-server TCP communication
            # default: false
            #disable-tcp-compression = false
        }
    }
    
    # Setup the RavenDB snapshot store:
    snapshot-store {
        plugin = "akka.persistence.snapshot-store.ravendb"
        ravendb {
            # Qualified type name of the RavenDB persistence snapshot actor
            class = "Akka.Persistence.RavenDb.Snapshot.RavenDbSnapshotStore, Akka.Persistence.RavenDb"

            # Dispatcher used to drive snapshot storage actor
            plugin-dispatcher = "akka.actor.default-dispatcher"

            # URLs to the RavenDB cluster
            urls = ["http://localhost:8080"]
            
            # Database name where snapshots will be stored
            name = "AkkaStorage"
            
            # Create the database if it doesn't exist
            auto-initialize = false

            # Location of a client certificate to access a secure RavenDB database.
            # If a password is required, it should be stored in the `RAVEN_CERTIFICATE_PASSWORD` env variable. (Using hosting will store it automatically.)
            #certificate-path = "\\path\\to\\cert.pfx"

            # Name of a shared store (see Shared document stores) to use instead of the connection above.
            # When set, urls, name, certificate-path, http-version and disable-tcp-compression are not used.
            #store-name = ""

            # Timeout for 'save' requests sent to RavenDB, such as writing or deleting
            # as opposed to stream operations which may take longer and have a different timeout (12h).
            # Client will fail requests that take longer than this.
            # default: 30s
            #save-changes-timeout = 30s

            # Timeout for the health check request sent to RavenDB.
            # The snapshot store reports Unhealthy if the database does not respond within this time.
            # default: 5s
            #health-check-timeout = 5s

            # Http version for the RavenDB client to use in communication with the server
            # default: 2.0
            #http-version = "2.0"

            # Determines whether to compress the data sent in the client-server TCP communication
            # default: false
            #disable-tcp-compression = false
        }
    }
    
    query {
        # Configure RavenDB as the underlying storage engine for querying:
        ravendb {
            # Implementation class of the EventStore ReadJournalProvider
            class = "Akka.Persistence.RavenDb.Query.RavenDbReadJournalProvider, Akka.Persistence.RavenDb"

            # The interval at which to check for new ids/events
            # default: 3s
            #refresh-interval = 3s
  
            # The number of events to keep buffered while querying until they are delivered downstream.
            # default: 65536
            #max-buffer-size = 65536
        }
    }
}
```

## Health checks

Both the journal and the snapshot store support Akka.NET persistence health checks.  
Each health check sends a lightweight request to the configured database (it retrieves the database statistics),  
and therefore also verifies connectivity to the RavenDB server. No separate connectivity check is required.

Health checks are enabled through _Akka.Hosting_, using the journal and snapshot store builders,  
and are registered with the .NET health checks service (`Microsoft.Extensions.Diagnostics.HealthChecks`):

```csharp
builder.WithRavenDbPersistence(
    urls: new[] { "http://localhost:8080" },
    databaseName: "AkkaStorage",
    journalBuilder: journal => journal.WithHealthCheck(),
    snapshotBuilder: snapshot => snapshot.WithHealthCheck());
```

A health check reports one of the following statuses:
  * `Healthy`: the database responded successfully.
  * `Degraded`: the database responded, but the plugin's circuit breaker is open or half-open due to recent failures.
  * `Unhealthy`: the database is unavailable; for example, the server is unreachable, the database does not exist,
    or the request did not complete within `health-check-timeout`. The exception is included in the result.
  * `Unhealthy`: the plugin is still initializing. When `auto-initialize` is enabled, initialization includes creating the database.

The `health-check-timeout` setting (default: `5s`) defines how long a health check waits for the database to respond.
The first check on a new connection may take longer, because the client first retrieves the cluster topology with its own timeout.  
When using _Akka.Hosting_, configure it through the `HealthCheckTimeout` property of `RavenDbJournalOptions` and `RavenDbSnapshotOptions`.

Note:  
When these health checks are used by a liveness probe, allow the application to complete its startup first  
(for example, by configuring a Kubernetes `startupProbe`). Otherwise, the probe may restart the application while the plugin is still initializing.
## Lease

The `Akka.Coordination.RavenDB` package provides an Akka.NET lease backed by RavenDB, for features that support a lease,
such as Cluster Singleton and Cluster Sharding.

Each lease is a compare-exchange value (`akka/lease/<lease name>`) that holds its owner. Writes are conditional on the
value's index, so only one node can hold the lease. The owner refreshes the value every `heartbeat-interval`, and each write
sets the value to expire `heartbeat-timeout` later. When the owner cannot refresh the value, it considers the lease lost
before the value expires, at most one `heartbeat-interval` early.

When the owner releases the lease, the value is deleted and another node can take the lease at once. When the owner stops
without releasing it, RavenDB deletes the value after it expires, so another node can take the lease after `heartbeat-timeout`
plus up to the server's compare-exchange expiration interval (`Cluster.CompareExchangeExpiredDeleteFrequencyInSec`, 60 seconds by default).

The lease connects through the [shared store](#shared-document-stores) named by `store-name`; otherwise through its own
`urls` and `name`; otherwise through the default shared store.

Requirements:
  * The database must exist; the lease does not create it.
  * The clocks of the nodes and of the RavenDB servers must be synchronized.
  * `heartbeat-interval` must be less than a third of `heartbeat-timeout`, so at least two more writes are tried before the owner considers the lease lost, and a single failed write never loses it.
  * Lease names are compare-exchange keys: case-insensitive and limited to 512 bytes.

With _Akka.Hosting_, add the lease and pass the same options as the `LeaseImplementation` of the feature:

```csharp
var leaseOptions = new RavenDbLeaseOption { Urls = new[] { "http://localhost:8080" }, Name = "AkkaLeases" };

builder
    .WithRavenDbLease(leaseOptions)
    .WithSingleton<MySingletonKey>("my-singleton", Props.Create<MySingleton>(), new ClusterSingletonOptions
    {
        LeaseImplementation = leaseOptions
    });
```

With _HOCON_, set `use-lease` and add `RavenDbLease.DefaultConfiguration` as a fallback:

```hocon
akka.cluster.singleton.use-lease = "akka.coordination.lease.ravendb"

akka.coordination.lease.ravendb {
    #store-name = ""                          # a shared store; when set, urls, name and certificate-path are not used
    urls = ["http://localhost:8080"]
    name = "AkkaLeases"
    #certificate-path = "\path\to\cert.pfx"   # password in the RAVEN_CERTIFICATE_PASSWORD env variable
    #heartbeat-timeout = 120s
    #heartbeat-interval = 12s                     # default: max(5s, heartbeat-timeout / 10)
    #lease-operation-timeout = 15s
}
```

## Discovery

The `Akka.Discovery.RavenDB` package provides an Akka.NET service discovery method backed by RavenDB,
for Cluster Bootstrap and other features that use Akka.Discovery.

Each node stores a document (`akka/discovery/<service name>/<host>:<port>`) with its public host name and Akka.Management port,
and writes it again every `ttl-heartbeat-interval`. Each write sets the document's expiration (`@expires`) to the write time plus `ttl`,
and a lookup returns the nodes whose document has not expired. A node that shuts down gracefully deletes its document;
a node that stops unexpectedly is no longer found `ttl` after its last write.

The discovery connects through the [shared store](#shared-document-stores) named by `store-name`; otherwise through its own
`urls` and `name`; otherwise through the default shared store.

Requirements:
  * The database must exist; discovery does not create it.
  * Document expiration should be enabled on the database, so that expired documents are deleted. Lookups ignore expired documents
    regardless. Note that a RavenDB server without a license accepts an expiration frequency of no less than 36 hours.
  * The clocks of the nodes must be synchronized.
  * `public-port` must be the Akka.Management HTTP port of the node.
  * When several nodes run on the same host, set `akka.management.cluster.bootstrap.contact-point.filter-on-fallback-port = false`;
    otherwise Cluster Bootstrap ignores the contact points whose port differs from its fallback port.

With _Akka.Hosting_, add the discovery method and Cluster Bootstrap with the same service name:

```csharp
builder
    .WithRavenDbDiscovery(new[] { "http://localhost:8080" }, "AkkaDiscovery", serviceName: "my-service")
    .WithClusterBootstrap(options => options.ContactPointDiscovery.ServiceName = "my-service");
```

With _HOCON_, set the discovery method and add `RavenDbDiscoverySettings.DefaultConfiguration` as a fallback:

```hocon
akka.discovery.method = ravendb

akka.discovery.ravendb {
    urls = ["http://localhost:8080"]
    name = "AkkaDiscovery"
    service-name = "my-service"
    #store-name = ""                          # a shared store; when set, urls, name and certificate-path are not used
    #public-hostname = ""                     # default: akka.remote.dot-netty.tcp.public-hostname, then the machine name
    #public-port = 8558
    #certificate-path = "\path\to\cert.pfx"   # password in the RAVEN_CERTIFICATE_PASSWORD env variable
    #read-only = false                        # true: look up other nodes without registering this node
    #ttl = 90s                                # how long a node is found after its last successful write
    #ttl-heartbeat-interval = 30s             # at most half of ttl
    #operation-timeout = 10s                  # timeout of a single write
}

akka.management.cluster.bootstrap.contact-point-discovery.service-name = "my-service"
```

## Shared document stores

The `Akka.RavenDB.Common` package keeps RavenDB document stores that the plugins of an actor system can share, so that
plugins connected to the same database use one store and one connection pool.

Stores have names; the store named `default` is the default store. A store comes from one of two places:
  * The `akka.ravendb.stores.<name>` configuration section. The store is created on first use, with the RavenDB default conventions
    and `LoadBalanceBehavior.UseSessionContext`, and disposed when the actor system terminates. Names with the same connection
    (URLs, database and certificate) share one store, unless their conventions are changed.
  * A store that the application creates and passes in. The application initializes it and disposes it after the actor system
    terminates; the plugins never dispose it.

A store name may contain only letters, digits, `-` and `_`, and may be defined in only one of these places.

With _Akka.Hosting_ (package `Akka.RavenDB.Common.Hosting`):

```csharp
builder
    .WithRavenDbStore(new[] { "http://localhost:8080" }, "Akka")                   // the default store
    .WithRavenDbStore("analytics", new[] { "http://localhost:8080" }, "Analytics",
        configureConventions: conventions => conventions.MaxNumberOfRequestsPerSession = 50)
    .WithRavenDbStore("external", documentStore);                                  // created by the application
```

With _HOCON_:

```hocon
akka.ravendb.stores {
    default {
        urls = ["http://localhost:8080"]
        name = "Akka"
        #certificate-path = "\path\to\cert.pfx"   # password in the RAVEN_CERTIFICATE_PASSWORD env variable
    }
    analytics {
        urls = ["http://localhost:8080"]
        name = "Analytics"
    }
}
```

A store created by the application, and conventions for a configured store, are passed in code with `RavenDbStoresSetup`:

```csharp
var setup = BootstrapSetup.Create().WithConfig(config)
    .And(new RavenDbStoresSetup()
        .AddStore("external", documentStore)
        .ConfigureConventions("analytics", conventions => conventions.MaxNumberOfRequestsPerSession = 50));
var system = ActorSystem.Create("my-system", setup);
```

The journal and the snapshot store use a shared store only when `store-name` is set; otherwise each keeps its own connection.
With a shared store, the connection and conventions settings of the plugin are not used, the plugin never disposes the store,
and the store must use `LoadBalanceBehavior.UseSessionContext` (stores created from `akka.ravendb.stores` do), because the
journal sends the requests of each persistence id to one node. The store must also keep optimistic concurrency disabled, because
the journal writes in cluster-wide transactions, and keep the default collection names of the plugin's documents, because the
document IDs are built from them. The plugin checks these conventions when it starts. With _Akka.Hosting_:

```csharp
builder
    .WithRavenDbStore(new[] { "http://localhost:8080" }, "Akka")
    .WithRavenDbPersistence(
        journal => journal.StoreName = RavenDbStoreSettings.DefaultStoreName,
        snapshot => snapshot.StoreName = RavenDbStoreSettings.DefaultStoreName);
```
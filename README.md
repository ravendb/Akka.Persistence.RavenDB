# Akka.Persistence.RavenDB

Akka.Persistence.RavenDB is a persistence plugin for Akka.NET that integrates RavenDB as a durable storage backend.  
It allows persisting journal events and snapshots of your Akka.NET actors to a RavenDB database.  
Querying is supported through the Akka.Persistence query interface, with RavenDB serving as the underlying storage engine.  

The integration is split into the following packages:

| Package | Description |
|---|---|
| `Akka.Persistence.RavenDB` | Journal, snapshot store and persistence queries |
| `Akka.Persistence.RavenDB.Hosting` | _Akka.Hosting_ support for the persistence plugin |
| `Akka.Coordination.RavenDB` | Lease, for example for Cluster Singleton and Cluster Sharding |
| `Akka.Discovery.RavenDB` | Service discovery, for example for Cluster Bootstrap |
| `Akka.RavenDB.Common` | The shared document store. Installed automatically with the packages above |
| `Akka.RavenDB.Common.Hosting` | _Akka.Hosting_ support for the shared document store |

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
            # default: 2.0, or the version of the shared store when the plugin uses it
            #http-version = "2.0"

            # Determines whether to compress the data sent in the client-server TCP communication
            # default: false, or the value of the shared store when the plugin uses it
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
            # default: 2.0, or the version of the shared store when the plugin uses it
            #http-version = "2.0"

            # Determines whether to compress the data sent in the client-server TCP communication
            # default: false, or the value of the shared store when the plugin uses it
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

Each lease is a RavenDB compare-exchange value, so only one node can hold it. The owner refreshes the lease every `heartbeat-interval`:
  * When the owner releases the lease, another node can take it at once.
  * When the owner stops without releasing it, another node can take it after `heartbeat-timeout`, plus up to 60 seconds until RavenDB
    deletes the expired value (the server setting `Cluster.CompareExchangeExpiredDeleteFrequencyInSec`).
  * When the owner cannot refresh the lease, it considers the lease lost before the value expires.

Requirements:
  * A configured [shared document store](#shared-document-store), whose database exists.
  * Synchronized clocks on the nodes and the RavenDB servers.
  * `heartbeat-interval` must be less than a third of `heartbeat-timeout`.
  * Lease names are case-insensitive and limited to 512 bytes, including the `akka/lease/` prefix.

With _Akka.Hosting_, add the lease and pass the same options as the `LeaseImplementation` of the feature:

```csharp
var leaseOptions = new RavenDbLeaseOption();

builder
    .WithRavenDbStore(new[] { "http://localhost:8080" }, "AkkaStorage")
    .WithRavenDbLease(leaseOptions)
    .WithSingleton<MySingletonKey>("my-singleton", Props.Create<MySingleton>(), new ClusterSingletonOptions
    {
        LeaseImplementation = leaseOptions
    });
```

With _HOCON_, configure the shared store, set `use-lease` and add `RavenDbLease.DefaultConfiguration` as a fallback:

```hocon
akka.cluster.singleton.use-lease = "akka.coordination.lease.ravendb"

akka.coordination.lease.ravendb {
    #heartbeat-timeout = 120s
    #heartbeat-interval = 12s                 # default: max(5s, heartbeat-timeout / 10)
    #lease-operation-timeout = 15s
}
```

## Discovery

The `Akka.Discovery.RavenDB` package provides an Akka.NET service discovery method backed by RavenDB,
for Cluster Bootstrap and other features that use Akka.Discovery.

Each node registers itself with a document that it renews every `ttl-heartbeat-interval`. A lookup returns the nodes whose
registration has not expired:
  * A node that shuts down gracefully is removed at once.
  * A node that stops unexpectedly is no longer returned `ttl` after its last heartbeat.

Requirements:
  * A configured [shared document store](#shared-document-store), whose database exists and allows automatic indexes.
  * Synchronized clocks on the nodes and the RavenDB servers.
  * [Document expiration](#document-expiration) enabled on the database, to delete the documents of nodes that stopped unexpectedly.
  * `public-port` must be the Akka.Management HTTP port of the node.
  * An application that only looks up the nodes of a cluster needs a `service-name` of its own, because every application that uses
    this discovery method also registers itself.
  * When several nodes run on the same host, set `akka.management.cluster.bootstrap.contact-point.filter-on-fallback-port = false`.

With _Akka.Hosting_, add the discovery method and Cluster Bootstrap with the same service name:

```csharp
builder
    .WithRavenDbStore(new[] { "http://localhost:8080" }, "AkkaStorage")
    .WithRavenDbDiscovery(options => options.ServiceName = "my-service")
    .WithClusterBootstrap(options => options.ContactPointDiscovery.ServiceName = "my-service");
```

With _HOCON_, configure the shared store, set the discovery method and add `RavenDbDiscoverySettings.DefaultConfiguration` as a fallback:

```hocon
akka.discovery.method = ravendb

akka.discovery.ravendb {
    service-name = "my-service"
    #public-hostname = ""                     # default: akka.remote.dot-netty.tcp.public-hostname, then the machine name
    #public-port = 8558
    #ttl = 90s                                # how long a node is found after its last heartbeat
    #ttl-heartbeat-interval = 30s             # at most half of ttl
    #operation-timeout = 10s                  # timeout of a single heartbeat
}

akka.management.cluster.bootstrap.contact-point-discovery.service-name = "my-service"
```

## Shared document store

The lease, the discovery and the persistence plugin can share one RavenDB document store per actor system
(package `Akka.RavenDB.Common`). The lease and the discovery require it; for persistence it is optional.

With _Akka.Hosting_ (package `Akka.RavenDB.Common.Hosting`):

```csharp
builder.WithRavenDbStore(new[] { "http://localhost:8080" }, "AkkaStorage");
```

With _HOCON_:

```hocon
akka.ravendb {
    urls = ["http://localhost:8080"]
    name = "AkkaStorage"
    #certificate-path = "\\path\\to\\cert.pfx"  # password in the RAVEN_CERTIFICATE_PASSWORD env variable
    #http-version = "1.1"             # default: the default of the RavenDB client
    #disable-tcp-compression = true   # default: the default of the RavenDB client
}
```

The store is created on first use and disposed when the actor system terminates.

To use the connection of a store that the application created, pass it with `WithRavenDbStore(documentStore)`, or without _Akka.Hosting_:

```csharp
var setup = BootstrapSetup.Create().WithConfig(config).And(new RavenDbDocumentStoreSetup(documentStore));
var system = ActorSystem.Create("my-system", setup);
```

The shared store takes the connection of this store: its URLs, database, certificate and these conventions: `HttpVersion`,
`DisableTcpCompression`, `DisableTopologyUpdates`, `HttpClientType` and `CreateHttpClient`. Its other conventions (such as serialization) and
its event handlers do not apply to the shared store. When the connection needs a request header (`OnBeforeRequest`) or an `HttpVersionPolicy`,
set it in `CreateHttpClient`, with a `DelegatingHandler`.
The application disposes its store after the actor system terminates: the shared store uses the same certificate object.

### Document expiration

When the application starts, `WithRavenDbStore` enables [document expiration](https://docs.ravendb.net/7.2/documents/document-expiration/client-api)
on the default database of the shared store, whichever plugins use it. When expiration is disabled or not configured, it is enabled with a
delete frequency of 36 hours. When it is already enabled, its configuration is not changed.
The discovery needs it to delete the documents of nodes that stopped unexpectedly.

With _Akka.Hosting_ and a store configured in _HOCON_, call `builder.WithRavenDbStore()` without arguments.
Without _Akka.Hosting_, enable expiration after creating the actor system:

```csharp
await RavenDbDocumentStore.Get(system).EnableExpirationAsync();
```

Expiration applies to every document in the database that has an `@expires` in its metadata, not only to the discovery documents.
On a secured server, enabling it requires a certificate with database admin access. The application start waits for the call; when it
fails or takes more than 10 seconds, a warning is logged and the start continues.

The database must exist when the application starts. When the persistence plugin creates it (`auto-initialize`), the first start logs the
warning, and expiration is enabled at the next start.

### Persistence

The journal and the snapshot store use the shared store in two cases:
  * Their configuration sets neither `urls` nor `name`: they use the database of the shared store.
  * Their configuration has the same connection settings as the shared store (URLs, certificate, `http-version` and
    `disable-tcp-compression`) and no `ModifyDocumentConventions`: they use the shared store with their own database.
    An `http-version` or `disable-tcp-compression` that is not set follows the shared store.

When `urls` or `name` is set and the second case does not apply, the journal or the snapshot store creates its own store.
When neither is set, the plugin uses the conventions of the shared store. It fails to start when it sets `ModifyDocumentConventions`, or an
`http-version` or `disable-tcp-compression` that differs from the shared store.

**Upgrading:** persistence without `urls` and `name` used the `AkkaStorage` database on `http://localhost:8080`. With a shared store it uses
the database of that store. To keep the existing events, set `name = "AkkaStorage"` in the journal and snapshot store sections.

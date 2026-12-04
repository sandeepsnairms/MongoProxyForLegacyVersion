# Legacy MongoDB migration compatibility proxy

Use this read-only proxy to let a migration tool with a modern MongoDB driver read
from **legacy MongoDB 3.2, 3.4 or 3.6** when the tool can no longer connect directly.
The migration tool connects to the proxy as its **source** and writes directly to the
current **Azure DocumentDB** destination.

The proxy bridges the driver/wire-protocol gap for supported source reads without
requiring a driver downgrade or document-model changes. It is implemented in C#/.NET 10.
It does not upgrade the source server or emulate every command available on a newer server.

## Choose your migration workflow

### Offline migration: copy through this proxy

1. Stop application writes for the offline migration window.
2. Configure this proxy with the legacy source's host and port.
3. Give the migration tool a source connection string pointing to this proxy, using a
   read-only account on the legacy source.
4. Configure Azure DocumentDB as the migration tool's destination and run the copy.
5. Validate the migrated data before pointing the application at the destination.

Only source reads pass through this proxy. Destination writes, collection/index creation
and migration-job orchestration belong to the migration tool, not this proxy.

**Check your tool's query shapes first.** Supported discovery, counts, range reads,
sampling and cursor operations are listed in the [command inventory](Proxy-Command-Inventory.md).
Arbitrary aggregation and some automatic preparation/partitioning queries are not supported;
successful connection alone does not establish end-to-end migration compatibility.

### Online migration: baseline copy plus a separate delta job

![Online migration pipeline from legacy MongoDB to Azure DocumentDB using a read-only baseline proxy and a separate dual-write and delta synchronization path](legacy-mongodb-to-azure-documentdb-migration-pipeline.png)

Legacy sources may have no change streams, or capabilities too limited for a modern
migration tool. **This read-only proxy does not provide change streams, even for 3.6.**
Use it for the baseline copy, and use the separate
[dual-write proxy](https://github.com/sandeepsnairms/AzDocumentDB_Proxy_WithDualWrites#mongodb-version-compatibility)
on the application's write path to capture ongoing changes on a newer server.

| Connection | Purpose |
|---|---|
| Application to dual-write proxy to legacy source | Keep the application using its existing source while writes continue. |
| Dual-write proxy to a newer secondary/mirror server | Copy application writes to a server configured with the required change-stream capabilities. |
| Baseline migration job to this read-only proxy | Read the legacy source and copy its data to Azure DocumentDB. |
| Second migration job directly to the newer secondary | Consume captured changes and apply the delta to the same Azure DocumentDB destination. |

Here, **secondary** means the dual-write mirror destination, not a secondary member of the
legacy source's replica set.

Recommended sequence:

1. Prepare the newer secondary using the dual-write proxy's setup requirements. Enable
   and verify the change-stream features required by the migration tool.
2. Route **all application writers** through the dual-write proxy before starting the
   baseline copy. Verify that inserts, updates and deletes, including operations on
   pre-existing source documents, are correctly mirrored.
3. Establish and retain a change-capture start checkpoint **before the baseline begins**.
   Keep enough change-stream history for the entire copy and catch-up period.
4. Run the baseline/offline-copy phase through this read-only proxy into Azure DocumentDB.
   In this combined workflow the application remains live; this phase alone is not a
   consistent offline snapshot.
5. After the baseline copy, run a second migration job against the newer secondary,
   starting from the retained checkpoint, to synchronize the recorded delta. Use the
   migration tool's delta/CDC mode, not a fresh copy that clears the destination.
6. For cutover, quiesce application writes, drain the asynchronous mirror, allow delta
   synchronization to catch up, validate the destination, then switch the application.

Do not wait until the baseline finishes to establish change capture: earlier changes may
otherwise be missed or expire. The migration tool must reconcile overlap with the baseline,
ordering, duplicate events and deletes. The secondary's current documents alone are not a
complete change history.

The dual-write proxy, secondary initialization, checkpoint retention and second migration
job are separate components; this repository does not configure or orchestrate them.
Validate the combined workflow with your migration tool before production use.
The application driver must still support the legacy source and the dual-write proxy's
documented command protocol; that proxy is not the modern-driver compatibility bridge.

## Build and run

Requires a .NET 10-compatible SDK and .NET 10 runtime. Configure NuGet sources for your
environment.

```powershell
dotnet build LegacyMongoProxy.slnx
$env:Proxy__BackendHost = 'legacy-db.example.internal'
$env:Proxy__BackendPort = '27017'
dotnet run --project .\src\LegacyMongoProxy
```

By default the listener binds to `127.0.0.1:27017`. For a migration tool on another machine,
set `Proxy__ListenAddress` to the intended private interface, restrict network access and
configure TLS before connecting remotely.

Configuration is available through [appsettings.json](src/LegacyMongoProxy/appsettings.json)
and `Proxy__` environment variables. The executable loads configuration from its working
directory; environment variables avoid deployment-dependent file lookup.

### Migration-tool source connection string

With frontend TLS configured:

```text
mongodb://reader:<URL-encoded-password>@proxy.example.internal:27017/app?authSource=admin&authMechanism=SCRAM-SHA-1&directConnection=true&retryWrites=false&tls=true
```

For isolated local plaintext testing only:

```text
mongodb://reader:<URL-encoded-password>@127.0.0.1:27017/app?authSource=admin&authMechanism=SCRAM-SHA-1&directConnection=true&retryWrites=false
```

- Use the **legacy source's** username, password and authentication database. The proxy
  forwards SCRAM-SHA-1 authentication; it does not create users or store a service password.
- Grant database `read` privileges. Database enumeration additionally requires the native
  cluster-level `listDatabases` action; `hostInfo` requires its own cluster-level privilege.
  Native authorization failures are preserved.
- Do not configure replica-set discovery, compression, Stable API, explicit sessions,
  read concerns or non-primary read preferences on this source connection.
- Configure the DocumentDB destination separately. Never use this read-only endpoint as
  the migration destination or the application's write endpoint.

### TLS

```powershell
$env:Proxy__FrontendCertificatePath = 'C:\certificates\proxy.pfx'
# Inject the PFX password through your deployment's secret mechanism.
$env:Proxy__BackendTls = 'true'
$env:Proxy__BackendTlsServerName = 'legacy-db.example.internal'
```

The frontend PFX must contain a private key, and clients must trust its certificate.
For backend TLS, install the source's CA roots in the proxy's trust store; certificate
and hostname validation are enforced. Test legacy TLS/cipher interoperability before
deployment. SCRAM-SHA-256, X.509 authentication and mutual TLS are not implemented.

## Package and run as a container

Requires **PowerShell** and either a running **Podman** machine/engine or **Docker**
configured for Linux containers. A host .NET SDK is not required: the multi-stage
[Dockerfile](Dockerfile) builds the application and packages only the published output
and .NET 10 runtime. The final image runs as a non-root user.

**Tested on Podman:** image build, archive export/import and a packaged-runtime smoke
test against MongoDB 3.4 passed on Windows ARM64 using a Linux ARM64 image.
Docker commands are provided but were not executed here; cross-architecture builds
were not tested.

### 1. Build an image

From the repository root, choose either engine:

```powershell
.\tools\Build-Container.ps1 -Engine podman -ImageTag localhost/legacy-mongo-proxy:1.0.0
# Or:
.\tools\Build-Container.ps1 -Engine docker -ImageTag localhost/legacy-mongo-proxy:1.0.0
```

The [packaging script](tools/Build-Container.ps1) can also be called from another working
directory; it finds the build context relative to itself. Configure the repository's
NuGet sources for your environment before building.

Images use the builder's default Linux architecture. To select a deployment architecture,
add `-Platform linux/amd64` or `-Platform linux/arm64`; the engine must support building
that platform, natively or through configured emulation. On Podman machines where the
build fails because of local cgroup/isolation issues, add `-UseChrootIsolation`.
The Podman test environment also required `--cgroups=disabled` on `podman run`;
use this only for that local environment issue, not as a production default.

### 2. Transfer the image

**Option A: export an archive**, for an offline host or another machine:

```powershell
.\tools\Build-Container.ps1 -Engine podman -ImageTag localhost/legacy-mongo-proxy:1.0.0 `
  -ArchivePath .\artifacts\legacy-mongo-proxy-1.0.0.tar
podman load --input .\artifacts\legacy-mongo-proxy-1.0.0.tar
```

Copy the archive to the destination before loading it. Use `-Engine docker` to build/export
with Docker and `docker load --input ...` to import there. Archives use the Docker-compatible
image format; an existing archive is never overwritten. Build outputs under `artifacts`
are excluded from Git and the build context.

**Option B: push to your registry**, for a container host or managed container service:

```powershell
podman tag localhost/legacy-mongo-proxy:1.0.0 registry.example.com/migration/legacy-mongo-proxy:1.0.0
podman login registry.example.com
podman push registry.example.com/migration/legacy-mongo-proxy:1.0.0
```

Replace the registry with your own; use `docker` for the equivalent Docker commands.
The build script does not log in, publish images or provision cloud resources.

### 3. Run and verify

```powershell
podman run --detach --name legacy-read-proxy -p 127.0.0.1:27017:27017 `
  -e Proxy__BackendHost=host.containers.internal -e Proxy__BackendPort=27018 `
  localhost/legacy-mongo-proxy:1.0.0
podman logs legacy-read-proxy
```

For Docker, replace `podman` with `docker` and use `host.docker.internal` for a source
running on the host. Docker Engine on Linux may additionally require
`--add-host host.docker.internal:host-gateway`. For a remote legacy server, use its
resolvable hostname instead. `127.0.0.1` inside a container means the container itself.

This example publishes only to local loopback and uses a plaintext local source.
Connect the migration tool to `127.0.0.1:27017` using the source connection string above;
verify `ping`, `buildInfo` and a permitted collection read before starting a job.
If the image was pushed rather than loaded, use its registry-qualified tag when running it.

For remote/production hosting:

- Publish container **TCP port 27017**, not HTTP/HTTPS ingress. Managed container platforms
  must support raw TCP, private source connectivity and long-lived connections.
- Restrict the listener to the intended network. Configure frontend/backend TLS as described
  above; mount certificates read-only and pass container-visible certificate paths.
- Inject PFX passwords through the platform's secret mechanism, not the image or build arguments.
- Set appropriate memory, connection limits and operation timeouts for the migration.
  Keep the instance running during a job; scale-to-zero or replacement interrupts cursors.
  Multiple replicas require TCP affinity and tool-level recovery.

To stop/remove this local container without changing the source database:

```powershell
podman stop legacy-read-proxy
podman rm legacy-read-proxy
```

## Supported source operations and limits

| Area | Supported behavior |
|---|---|
| Source versions | One configured **standalone** MongoDB 3.2, 3.4 or 3.6 endpoint; no replica-set/sharded routing. |
| Discovery | `listDatabases`, `listCollections`, `listIndexes`, with restricted options and native permissions. |
| Reads | Allowlisted `find` filters, projection, sort, skip, limit and batch size. |
| Counts/statistics | Native `count`, restricted `CountDocuments` aggregation and `collStats`. |
| Sampling | Unfiltered `$sample`-only aggregation; not arbitrary filtered/projected partition sampling. |
| Cursor lifecycle | Multi-batch reads, `getMore`, `killCursors` and early disposal. |
| Data fidelity | BSON types and native backend errors preserved; Decimal128 requires source 3.4/3.6. |
| Infrastructure | Handshake, `ping`, `buildInfo`, SCRAM-SHA-1, restricted `connectionStatus`/`hostInfo`. |
| Not supported | Writes/DDL, change streams, sessions, transactions, explicit consistency metadata, arbitrary commands/operators. |

See the [command inventory](Proxy-Command-Inventory.md) for exact accepted
options and known migration-tool query gaps. Unsupported requests fail explicitly rather
than having options silently removed.

Version reporting is deliberately separate from protocol compatibility: `buildInfo` reports
synthetic **3.6.0** for a 3.6 source and **3.4.0** for a 3.2/3.4 source. The frontend wire-9
handshake lets the tested modern drivers connect; neither value promises newer-server
features. No logical sessions, change-stream capabilities or backend topology addresses
are advertised.

Default limits include a 30-second operation deadline, 10-second connection timeout,
600-second idle timeout, 64 frontend connections and 32 MiB frames. Increase
`Proxy__OperationTimeoutSeconds` for long migration counts or sampling as needed.
Only `count` and `aggregate` accept native `maxTimeMS`; the gateway deadline is independent
and may expire first.

Cursor continuation depends on the originating backend connection and proxy process.
Use TCP affinity when load balancing. There is no automatic cursor recreation, authenticated
backend reconnection or failover; interrupted reads require deliberate migration-tool recovery.
Logs exclude passwords, authentication payloads and query/document contents by default.

## Troubleshooting

| Symptom | Action |
|---|---|
| Driver cannot connect | Check proxy/source reachability, the standalone source requirement, TLS trust and explicit SCRAM-SHA-1 settings. |
| Native authorization error | Check the source account and database/cluster privileges; the proxy cannot grant additional access. |
| Code 115 / unsupported command, option or operator | Check the named feature against the inventory and the tool's preparation/partitioning settings. Do not mask the error by stripping options or raising the advertised wire version. |
| Code 43 / cursor not found | The originating connection may have closed, or the cursor belongs to another identity/namespace. Restart the affected read through the tool's recovery path. |
| Code 50 / deadline expired | Check the gateway operation timeout and any native count/aggregate `maxTimeMS`. A gateway deadline closes the backend socket. |
| Tool requires change streams or sessions on this endpoint | Use it only for baseline reads; configure the separate newer-secondary delta workflow described above. |

## Compatibility testing

The latest real-server suite exercised MongoDB.Driver **3.1.0** against MongoDB
**3.2.21, 3.4.24 and 3.6.23**. An earlier, smaller baseline also exercised Driver
**3.14.1**. Other tool/driver versions and complete migration workflows require validation.
See the [verified compatibility summary](Proxy-Command-Inventory.md#6-verified-compatibility)
for test results and limitations.

```powershell
dotnet test LegacyMongoProxy.slnx --filter 'Category!=Integration&Category!=Seed'
.\tools\Test-Legacy.ps1 -Engine podman
```

The integration harness uses disposable synthetic databases; never run seed tests against
customer data. A unit-only run is not proof of legacy-server compatibility.

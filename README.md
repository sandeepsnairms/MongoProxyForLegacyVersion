# Legacy MongoDB migration compatibility proxy

Use this read-only proxy to let a migration tool with a modern MongoDB driver read
from **legacy MongoDB 2.6, 3.0, 3.2, 3.4 or 3.6** when the tool can no longer connect directly.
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

- Use the **legacy source's** username, password and authentication database. By default,
  the proxy forwards SCRAM-SHA-1 on MongoDB 3.0 and newer without storing passwords.
  MongoDB 2.6 requires the explicitly configured credential bridge below.
- Grant database `read` privileges. Database enumeration additionally requires the native
  cluster-level `listDatabases` action; `hostInfo` requires its own cluster-level privilege.
  Native authorization failures are preserved.
- Do not configure replica-set discovery, compression, Stable API, explicit sessions,
  read concerns or non-primary read preferences on this source connection.
- Configure the DocumentDB destination separately. Never use this read-only endpoint as
  the migration destination or the application's write endpoint.

### MongoDB 2.6 / MONGODB-CR authentication

MongoDB 2.6 does not support SCRAM. For authenticated access, explicitly configure
`MongoCrCredentials` with each permitted source username, password and authentication
database. The modern client still uses **SCRAM-SHA-1** in the connection strings above.
The proxy terminates that exchange, verifies the client proof, then authenticates to
the source using **MONGODB-CR on the same backend connection**.

```powershell
$env:Proxy__MongoCrCredentials__0__Database = 'admin'
$env:Proxy__MongoCrCredentials__0__Username = 'reader'
# Inject Proxy__MongoCrCredentials__0__Password through your deployment's secret mechanism.
```

Add entries numbered `1`, `2`, etc. for other source identities; do not map every user
to a shared privileged account. This opt-in mode stores configured passwords in process
memory and is **not end-to-end SCRAM forwarding or conversion of SCRAM-SHA-256**.
Never commit passwords to configuration or bake them into images. A remote/non-loopback
listener requires frontend TLS when the bridge is enabled, including container listeners.
Use backend TLS where supported and isolate legacy sources on a trusted network.

The bridge can also serve MongoDB 3.0 users that retain MONGODB-CR credentials after
an upgrade. Leave it unconfigured for normal 3.0 SCRAM forwarding; it is rejected on
sources newer than 3.0. Without configured credentials, authenticated 2.6 access fails
explicitly; unauthenticated sources can still serve permitted reads.

For Podman/Docker deployment, credential prompts and the client connection string,
follow the [PowerShell deployment guide](#automated-authenticated-deployment).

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

The production deployment model covered by this guide is **one customer-managed
VM running Docker or Podman with Linux containers**. Use one proxy container per
configured source. The same image and deployment script support production on the
VM and isolated local testing; only the generated localhost certificate is test-only.

### Production VM responsibilities

Before deploying, the customer or VM administrator must:

- Provision and patch the VM, install PowerShell 7.5+ and Docker or Podman, and
  configure the engine to start after a VM reboot.
- Provide private connectivity to the legacy source. Restrict the published proxy
  TCP port to authorized migration clients; do not expose it to the public internet.
- Arrange the proxy's DNS name, trusted TLS certificate and certificate renewal.
  The certificate request below can be sent to the customer's IT/security team.
- Protect source credentials and certificate files, restrict administrative access,
  and set VM/container resource limits appropriate to the tested migration workload.
- Monitor the VM, container failures and certificate expiry. Schedule updates and
  restarts with migration operators: replacing the container loses active cursors.

The PS1 deploys and verifies the proxy container; VM provisioning, host hardening,
firewall rules, resource limits, monitoring and certificate renewal are not automated.

### Automated authenticated deployment

Use [Deploy-Container.ps1](tools/Deploy-Container.ps1) to build, configure, start and
verify the container **on the VM**. Run the examples from a repository checkout on
that VM; certificate paths refer to files on that VM. Requires **PowerShell 7.5+**,
a running **Podman** or **Docker**
Linux-container engine, a reachable source, and an existing collection accessible to
a [read-only source account](#migration-tool-source-connection-string).
A host .NET SDK or MongoDB client is not required. The script does not install an
engine, create source users/data, configure DNS/firewalls, or provision cloud resources.

From the repository root, run this local-test example for **MongoDB 2.6** (also
applicable to upgraded **3.0 MONGODB-CR** users). Replace the source and database values:

```powershell
.\tools\Deploy-Container.ps1 -Engine podman `
  -BackendHost host.containers.internal -BackendPort 27017 `
  -Database mydb -Collection records -AuthenticationDatabase admin `
  -AuthenticationMode MongoCr -HostPort 27028 `
  -CreateLocalCertificate -TrustLocalCertificate
```

Enter the source username/password and a new PFX password when prompted. The script
builds the images, creates a 30-day localhost certificate, starts the non-root proxy,
and verifies TLS, SCRAM-SHA-1 authentication, `ping`, native `buildInfo` and a
one-document read. It does not print passwords or document contents; an empty
collection reports zero documents.

`-CreateLocalCertificate` is for loopback-only testing, not production.
`-TrustLocalCertificate` explicitly trusts its public certificate in the Windows
**current-user** store; omit it if managing trust separately. Other clients/users
need their own trust configuration. Generated files are protected under the ignored
`artifacts\deploy\<container-name>` directory.

**For production, ask your IT/security team for the certificate files.** You do not
need to create them manually. First choose the name applications will use to reach
the proxy, for example `proxy.example.internal`. This is the **proxy's DNS name**,
not the application machine's name or the source MongoDB server's name.

Copy this request to your IT/security team, replacing the example name:

> Please provide a TLS server certificate for `proxy.example.internal`, issued by
> a certificate authority trusted by our application machines. Include that DNS
> name in the certificate's Subject Alternative Name (SAN).
> Supply a password-protected `proxy.pfx` file containing the certificate, its
> private key and the intermediate certificate chain. For an internal certificate
> authority, also supply its public root certificate as `issuing-root.cer`.
> Configure the DNS name to reach the proxy host and arrange certificate trust on
> application machines, including the container verification client where needed.

Receive the PFX and its password through your organization's approved secure
channels; never commit them to this repository. Agree who will renew the certificate
before it expires. Once you have the files, run the script below with their actual
paths and enter the PFX password when prompted:

```powershell
.\tools\Deploy-Container.ps1 -Engine podman `
  -BackendHost mongo-source.internal -Database mydb -Collection records `
  -AuthenticationDatabase admin -AuthenticationMode MongoCr `
  -ContainerName migration-source-proxy -HostPort 27028 `
  -ClientHost proxy.example.internal -PublishAddress 0.0.0.0 `
  -PfxPath C:\certs\proxy.pfx -ClientCaPath C:\certs\issuing-root.cer
```

The PFX should include its certificate chain. `-ClientCaPath` supplies the verification
client's trusted root; omit it for certificates trusted by the stock Linux image.
Application clients must trust the issuing CA independently. Never disable TLS validation.
The script loads and verifies the supplied certificate; it does not request or renew
production certificates. Automatic issuance requires an integration with your
organization's certificate authority or a domain-validation service.

| Option | When to use it |
|---|---|
| `-AuthenticationMode MongoCr` | MongoDB 2.6 or upgraded 3.0 MONGODB-CR accounts. Configures the credential bridge; clients still use SCRAM-SHA-1. |
| `-AuthenticationMode ScramSha1` | Ordinary MongoDB 3.0-3.6 SCRAM accounts. The verification client uses the credentials, but the proxy does not store bridge credentials. |
| `-AuthenticationDatabase` | Database containing the source user; defaults to `admin` and may differ from `-Database`. |
| `-Credential`, `-PfxPassword` | Supply a `PSCredential` and `SecureString` from a secret store instead of interactive prompts. Use raw passwords, not URI-encoded values. |
| `-ContainerName`, `-HostPort` | Choose an unused deployment name and host port; defaults are `legacy-read-proxy26` and `27026`. |
| `-Engine docker` | Use Docker instead of Podman. For a source on the host, normally use `host.docker.internal` instead of `host.containers.internal`; container localhost is not the host. |
| `-BackendTls`, `-BackendTlsServerName` | Enable validated source TLS and optionally override its certificate hostname. Custom source CAs must already be trusted in the runtime image. |
| `-SkipBuild`, `-ImageTag`, `-SmokeImageTag` | Reuse both previously built images under the specified tags. |
| `-UseChrootIsolation`, `-DisableCgroups` | Podman-only workarounds for hosts requiring these settings. |
| `-SkipHostReachabilityCheck` | Explicitly defer the host TCP connectivity check. Internal TLS/authentication/read checks still run. |

The script refuses existing container/volume names, restores process environment
variables, and removes its new container and certificate volume on deployment/check
failure. Generated certificates remain for diagnosis. To retry, choose a new
`-ContainerName` or reuse the existing certificate with `-PfxPath`.
VM/container administrators can inspect deployed environment secrets; restrict
that access and use the customer's approved secret-management process.

### Connect and manage the deployment

Use the printed connection string in your application, replacing `<password>` with
the **URL-encoded source password**. Clients must use `authMechanism=SCRAM-SHA-1`,
including for MongoDB 2.6. Before migrating, verify reads and multi-batch iteration
with your actual application driver against a known nonempty collection.

An unreachable published endpoint **fails deployment** by default. Check engine
forwarding, DNS and firewalls; some Windows Podman machines require a separately
configured, host-key-verified SSH tunnel. `-SkipHostReachabilityCheck` emits a warning
and defers this check only; it does not bypass TLS or configure a tunnel. An internal
read does not prove external connectivity or authentication through that endpoint.

Use your chosen container name below; substitute `docker` for Docker:

```powershell
podman logs --tail 50 legacy-read-proxy26
podman stop legacy-read-proxy26
podman start legacy-read-proxy26
# Remove only this proxy and its dedicated certificate copy, not source data:
podman rm --force legacy-read-proxy26
podman volume rm legacy-read-proxy26-certificates
```

The container uses `unless-stopped` restart policy; host-boot startup also requires
the engine's startup configuration. To update the deployment or rotate credentials,
remove its container and certificate volume, then rerun the script with the desired
settings. Reuse an existing certificate with `-PfxPath`, or choose a new
`-ContainerName` when generating another local certificate. This interrupts active
cursors; migration clients must recover rather than expecting transparent failover.
Generated host certificates and Windows trust are not removed automatically;
remove them when no longer needed.

**Validation:** authenticated deployment/read and failure rollback were tested with
Podman against MongoDB 2.6.12. Docker execution remains untested.

## Supported source operations and limits

| Area | Supported behavior |
|---|---|
| Source versions | One configured **standalone** MongoDB 2.6, 3.0, 3.2, 3.4 or 3.6 endpoint; no replica-set/sharded routing. |
| Discovery | `listDatabases`, `listCollections`, `listIndexes`, with restricted options and native permissions. |
| Reads | Allowlisted `find` filters, projection, sort, skip, limit and batch size. |
| Counts/statistics | Native `count`, restricted `CountDocuments` aggregation and `collStats`. |
| Sampling | Unfiltered `$sample`-only aggregation on 3.2/3.4/3.6; rejected on 2.6/3.0, with no sampling emulation. |
| Cursor lifecycle | Multi-batch reads, `getMore`, `killCursors` and early disposal. |
| Data fidelity | BSON types and native backend errors preserved; Decimal128 requires source 3.4/3.6. |
| Infrastructure | Handshake, `ping`, `buildInfo`, SCRAM-SHA-1 forwarding or the opt-in MONGODB-CR bridge, restricted `connectionStatus`/`hostInfo`. |
| Not supported | Writes/DDL, change streams, sessions, transactions, explicit consistency metadata, arbitrary commands/operators. |

See the [command inventory](Proxy-Command-Inventory.md) for exact accepted
options and known migration-tool query gaps. Unsupported requests fail explicitly rather
than having options silently removed.

On **2.6/3.0**, `find`/cursor operations use legacy collection wire messages, with
proxy-owned cursor IDs and bounded batch buffering. `find.skip` is limited to Int32.
Scalar `$type` requires numeric codes, not string aliases. On **2.6**, collection
discovery uses `system.namespaces` and accepts only an empty filter or exact string
`name` equality; index discovery uses `system.indexes` after checking collection existence.
Old one-way cursor kills return `cursorsUnknown`, not a fabricated server acknowledgement.
Tools that require `$sample` or broader discovery filters must use another supported path.

Version reporting is deliberately separate from protocol compatibility: `buildInfo` is
read from the source and preserves its actual **version, patch number, versionArray and
build metadata**. For example, a MongoDB 2.6.12 source reports `2.6.12`, not a synthetic
newer version. `proxyCompatibility.reportedVersionIsSynthetic` is `false`.
The frontend wire-9 handshake still lets the tested modern drivers connect; it does not
upgrade the source or promise newer-server features. No logical sessions, change-stream
capabilities or backend topology addresses are advertised.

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
**2.6.12, 3.0.15, 3.2.21, 3.4.24 and 3.6.23**. An earlier, smaller 3.2/3.4/3.6 baseline also exercised Driver
**3.14.1**. Other tool/driver versions and complete migration workflows require validation.
See the [verified compatibility summary](Proxy-Command-Inventory.md#6-verified-compatibility)
for test results and limitations.

```powershell
dotnet test LegacyMongoProxy.slnx --filter 'Category!=Integration&Category!=Pre32Integration&Category!=Seed'
.\tools\Test-Legacy.ps1 -Engine podman
# Tested Windows ARM64/Podman setup (requires QEMU in the Podman machine):
.\tools\Test-Legacy.ps1 -Engine podman -Versions '2.6','3.0','3.2','3.4','3.6' `
  -DisableCgroups -UseQemu -ContainerTests -DriverVersion 3.1.0
```

The integration harness uses disposable synthetic databases; never run seed tests against
customer data. A unit-only run is not proof of legacy-server compatibility.
On ARM64 with `-UseQemu`, the harness builds test-only 2.6/3.0 server images using
the original MongoDB binaries and a newer Debian libc to avoid legacy vsyscall failures
under emulation. This does not change the production proxy image or certify deployment
of these end-of-life database servers.

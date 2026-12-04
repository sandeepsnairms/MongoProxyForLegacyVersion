# Migration source command inventory

This document describes the **read-only legacy-source contract** used when a migration
tool connects through this proxy to MongoDB **2.6, 3.0, 3.2, 3.4 or 3.6** and copies data into current
Azure DocumentDB. It is a compatibility checklist, not a promise that every migration
tool, driver option or preparation query is supported.

For setup and the complete migration sequence, see the [README](README.md).

## 1. Scope and migration endpoints

| Migration activity | Endpoint | This proxy's responsibility |
|---|---|---|
| Offline/baseline source copy | Migration tool connects to this proxy; proxy connects to the legacy source. | Translate supported source reads for the modern migration driver. |
| Destination writes and index/collection creation | Migration tool connects directly to Azure DocumentDB. | None; writes through this proxy are denied. |
| Application traffic during an online migration | Application connects through the separate dual-write proxy to the legacy source. | None; this proxy is not on the application's write path. |
| Capture of ongoing changes | Dual-write proxy mirrors writes to a newer, change-stream-capable secondary. | None; no legacy-source change streams are exposed or emulated. |
| Delta synchronization after the baseline | Second migration job connects directly to that newer secondary and applies changes to the same destination. | None; the migration tool consumes the secondary's change streams. |

The secondary above is a **mirror destination**, not a legacy replica-set secondary.
See the [dual-write proxy's version/protocol requirements](https://github.com/sandeepsnairms/AzDocumentDB_Proxy_WithDualWrites#mongodb-version-compatibility).
The application's driver must remain compatible with the legacy source on that path.

For online migration, establish mirroring and a retained capture checkpoint **before**
the baseline copy. Starting the delta job later must not mean starting capture later.
Validate secondary initialization, mirrored updates/deletes of pre-existing documents,
history retention, baseline/delta overlap, replay ordering and final catch-up before cutover.
These are responsibilities of the combined migration workflow, not features of this gateway.

The command/scenario IDs below retain the original migration application's inventory
identifiers. The inventoried application uses MongoDB.Driver **3.1.0**; static call-site
requirements are not evidence of an end-to-end successful migration.

## 2. Source command inventory

| ID | Command / use | Current legacy-proxy contract |
|---|---|---|
| S01 | `buildInfo`: version detection | Forwarded to the source; native version, versionArray, build metadata and errors preserved, with separate proxy compatibility diagnostics. See section 5. |
| S02 | `hello`: endpoint detection | Adapted standalone handshake; does not advertise DocumentDB identity. |
| S03 | `isMaster` / `ismaster`: handshake/monitoring | Adapted standalone reply; no backend topology addresses or sessions. |
| S04 | `listDatabases`: database discovery | Run on `admin`; optional boolean `nameOnly`. Allowlisted `filter` on 3.4/3.6 only; requires native cluster-level `listDatabases` privilege. |
| S05 | `listCollections`: discovery and metadata | Optional allowlisted `filter`, `cursor.batchSize`, `nameOnly:false`, `authorizedCollections:false`. On 2.6, reads `system.namespaces`; only empty filters or exact string `name` equality are supported, and index namespaces are excluded. |
| S06 | `aggregate` with `$collStats`: existence probe | Rejected, including a following `$limit`. This differs from the native `collStats` command. |
| S07 | `listIndexes`: index metadata/existence fallback | String collection name, optional `cursor.batchSize`; native metadata and cursor lifecycle. On 2.6, checks native `collStats` for existence before reading `system.indexes`. Index writes denied. |
| S08 | `collStats`: collection size/count statistics | String collection name, optional positive integer `scale` up to Int32.MaxValue. Native statistics/errors; no newer-version field fabrication. |
| S09 | `count`: estimates and filtered range counts | Optional allowlisted `query`, nonnegative integer `skip`/`limit`, native `maxTimeMS`. `EstimatedDocumentCountAsync` supported. |
| S10 | `aggregate`: `CountDocuments` | Exact count pipeline described in section 3; native `maxTimeMS`. Not replaced with the different native `count` command. |
| S11 | `find`: `_id` type probe | Backend-supported scalar `$type`, allowed user filters, inclusion/exclusion projection and limit. |
| S12 | `find`: minimum/maximum ID | Allowed filter, `_id` projection, ascending/descending sort and limit. |
| S13 | `find`: range pagination | Allowed predicates, directional sort, projection, skip and limit. |
| S14 | `aggregate`: partition sampling | Only `$sample` stages on 3.2/3.4/3.6; rejected on 2.6/3.0. Inventoried `$match`/`$sample`/`$project` pipeline rejected on all versions. |
| S15 | `find`: full-document bulk read | Allowed empty/user/range filters, `batchSize`, and `noCursorTimeout:false`; raw BSON preserved. |
| S16 | `find`: read recovery | Allowed ID scans and `$in` fetches. Full application recovery orchestration not certified. |
| S17 | `find`: comparison reads | Allowed source reads; repair writes must use the destination, not this proxy. |
| S18 | `find` / `listCollections`: shard-key metadata lookup | Only ordinary authorized read shapes; no sharded routing or sharded-migration certification. |
| S19 | `aggregate` with `$listSearchIndexes` | Rejected. |
| S20 | Collection `$changeStream` | Rejected on every source version. Run delta capture against the newer secondary instead. |
| S21 | Database/cluster `$changeStream` | Rejected; not a legacy-source requirement for the separate-secondary workflow. |
| S22 | `aggregate`: random comparison sample | Unfiltered `$sample`-only aggregation on 3.2/3.4/3.6; no sampling emulation for 2.6/3.0. Filtered `$match`/`$sample` rejected. |
| S23 | `getMore`: ordinary batch continuation | Int64 cursor ID, `collection`, optional positive `batchSize`; routes to the original authenticated backend connection. |
| S24 | `killCursors`: early disposal | Identity/namespace checks and deliberate disconnect cleanup. On 2.6/3.0, mapped IDs and one-way OP_KILL_CURSORS; returns `cursorsUnknown`, never fabricated `cursorsKilled`. |

Unknown commands and unsupported options are denied, even when they are read-only.
Infrastructure also includes `ping`, SCRAM-SHA-1 `saslStart`/`saslContinue`,
`connectionStatus` with optional boolean `showPrivileges`, and option-free `hostInfo`.
`hostInfo` requires its native cluster privilege and returns actual source host metadata.

## 3. Query operators, aggregation and options

### Query predicates

These rules apply to `find.filter`, native `count.query` and the exact-count `$match`.

| Syntax | Contract |
|---|---|
| Implicit equality, `$eq`, `$ne`, `$gt`, `$gte`, `$lt`, `$lte` | Supported; comparison operands are literal BSON, including ordered embedded documents. |
| `$and`, `$or`, `$nor` | Recursively validated. |
| `$in`, `$nin`, `$all` | Literal arrays; nested operator documents rejected. |
| `$exists`, `$size`, `$not`, `$elemMatch` | Restricted, recursively validated forms. |
| `$type` | Scalar Int32/Int64 codes `1`..`18`, `-1`, `127`. Standard case-sensitive aliases including `number` require 3.2 or newer. Code `19`/`decimal` requires 3.4/3.6. Lists, code `0`, unknown aliases/codes and noninteger operands rejected. |
| BSON regular-expression values | Preserved with native backend semantics. |
| `$regex`/`$options` syntax, `$expr`, `$where`, arithmetic, text, geospatial and unknown operators | Rejected. |

Native array traversal and comparison semantics are preserved, not upgraded. A user filter
that parses as BSON is not necessarily supported; validate actual migration filters.

### Read options and pipelines

- **`find`:** `filter`, inclusion/exclusion `projection`, directional `sort` (`1`/`-1`),
  `skip`, `limit`, `batchSize`, `singleBatch`, and only `noCursorTimeout:false`.
  On 2.6/3.0, `skip` cannot exceed Int32.MaxValue.
  Computed, positional and operator projections are rejected.
- **Sampling:** `$sample:{size:<nonnegative integer>}` stages only, on 3.2 or newer.
  No filtered/projected sampling or arbitrary aggregation expressions.
- **Exact count:** `$match`, optional `$skip`, optional positive `$limit`, then exactly
  `$group:{_id:1,n:{$sum:1}}`. Stage order and all fields are validated.
  Standalone/arbitrary `$match`, `$skip`, `$limit`, `$group` and `$sum` are not enabled.
- **`aggregate.cursor`:** document with optional `batchSize`.
- **`maxTimeMS`:** only native `count` and `aggregate`; integer from 0 to Int32.MaxValue.
  Zero means no backend time limit. Ordinary `getMore.maxTimeMS` is rejected.
- **Metadata restrictions:** `listCollections.nameOnly:true`,
  `listCollections.authorizedCollections:true`, `listDatabases.authorizedDatabases`,
  newer index options and unknown options are rejected. Explicit false collection-listing
  defaults use native legacy full-metadata behavior, without emulating authorization filtering.
- **Statistics:** `collStats.scale` uses native integer size scaling; counts and
  `avgObjSize` are not scaled. Other options, including `verbose`, `indexDetails` and
  `maxTimeMS`, are rejected.
- **Always denied:** `$out`, `$merge`, other unsupported stages, collation, hints,
  tailable/await cursors, explicit read concerns, `$readPreference`, session/cluster metadata,
  Stable API, transactions and causal/snapshot semantics. Unsupported fields are never dropped.

The default gateway operation deadline is 30 seconds, independent of native `maxTimeMS`.
Set `Proxy__OperationTimeoutSeconds` appropriately for long counts/sampling; a gateway
deadline can expire first and closes the backend socket.

## 4. BSON preservation

Responses preserve BSON rather than round-tripping through JSON. This includes numeric
widths, Int64 values beyond JavaScript's exact integer range, ordered/document-valued IDs,
binary/UUID subtypes, ObjectIds, dates, timestamps, arrays, null, booleans, regex,
MinKey and MaxKey. Decimal128 requires source 3.4/3.6.

Tests cover raw documents with duplicate data-field names and legacy binary subtypes.
Duplicate command fields are rejected. Preservation is not conversion or emulation of
newer-server query semantics.

## 5. Version reporting and read-only boundary

| Native source | Actual backend wire version | Native `buildInfo.version` examples |
|---|---|---|
| MongoDB 2.6 | 2 | 2.6.12 |
| MongoDB 3.0 | 3 | 3.0.15 |
| MongoDB 3.2 | 4 | 3.2.21 |
| MongoDB 3.4 | 5 | 3.4.24 |
| MongoDB 3.6 | 6 | 3.6.23 |

The versions above are examples, not hardcoded responses. Each `buildInfo` request reads
the native source response, preserving its exact patch version, `versionArray` and other
build metadata. Native failures are preserved; missing or malformed version metadata
fails explicitly instead of substituting a version.
`proxyCompatibility` reports `reportedVersionIsSynthetic:false`, the actual
`backendWireVersion`, separate `frontendWireVersion:9`, and `readOnly:true`.

Use `buildInfo` rather than a driver's topology-inferred version for application version
branching. The frontend wire-9 contract allows tested modern drivers to connect; it is not
a source upgrade and does not imply sessions or change streams.

All writes and DDL are denied, including insert/update/delete, upserts, `findAndModify`,
collection/index creation, drops and write-capable aggregation. Use a legacy-source
read-only account as defense in depth. Destination operations and dual-write mirroring
use their own connections and credentials.

## 6. Verified compatibility

| Native backend | MongoDB.Driver 3.1.0 | MongoDB.Driver 3.14.1 |
|---|---|---|
| MongoDB 2.6.12 | 13/13 pre-3.2 integration cases passed | Not tested |
| MongoDB 3.0.15 | 13/13 pre-3.2 integration cases passed | Not tested |
| MongoDB 3.2.21 | 46/46 current integration cases passed | 38/38 earlier baseline cases passed |
| MongoDB 3.4.24 | 46/46 current integration cases passed | 38/38 earlier baseline cases passed |
| MongoDB 3.6.23 | 46/46 current integration cases passed | 38/38 earlier baseline cases passed |

The current suite passed **164 integration executions** and **232 unit cases** on Linux
using Podman on Windows ARM64; the 232 unit cases also passed on Windows Release.
The 2.6/3.0 suite explicitly tests unsupported sampling/type aliases, configured backend
authentication failures, unknown users, empty first batches, buffered cursor limits,
raw duplicate BSON fields, native errors and source-version reporting.
Negative cases prove rejection, not feature support. Driver 3.14.1 was not rerun for
the later metadata/count/statistics/type additions or this version expansion.

The ARM64 QEMU fixtures for 2.6/3.0 use unmodified official-image MongoDB binaries with
a newer Debian libc to avoid legacy vsyscall failures. See the
[test-only server Dockerfile](tools/LegacyServer.Dockerfile); this is not a production
server image. Native x64 execution and successful 3.0 MONGODB-CR authentication for
upgraded users were not exercised; 3.0 success cases use SCRAM forwarding.

Real-server tests exercise authentication, supported reads, parallel ranges, batching,
cursor isolation/cleanup, native errors and BSON preservation. They do **not** certify
complete migration-tool orchestration, the combined dual-write/delta workflow,
production TLS interoperability or performance under customer workloads.
Use the [legacy-server harness](tools/Test-Legacy.ps1) to reproduce the integration checks.

## 7. Connection and protocol requirements

- One configured **standalone** source. Replica sets, secondaries and mongos are rejected;
  no discovery, routing or failover.
- Dedicated backend TCP connections, with OP_QUERY `isMaster` discovery. Frontend OP_MSG
  commands translate to OP_QUERY/OP_REPLY through 3.4; 3.6 uses OP_MSG. On 2.6/3.0,
  collection reads and continuations use OP_QUERY/OP_GET_MORE, not unsupported find/getMore
  commands. Aggregation and 3.0 metadata command cursors also continue using OP_GET_MORE.
- Default authentication is connection-affine SCRAM-SHA-1 forwarding on 3.0 and newer.
  Authenticated 2.6 requires the opt-in `MongoCrCredentials` bridge: frontend SCRAM-SHA-1
  is verified against configured per-user passwords, then MONGODB-CR authenticates the
  same backend connection. The bridge also accepts 3.0 sources with legacy MONGODB-CR users
  and is rejected on newer sources. See [credential setup](README.md#mongodb-26--mongodb-cr-authentication).
  It stores injected passwords in memory and requires frontend TLS unless listening on loopback.
  No data access is allowed before bridge authentication completes.
- Speculative SHA-1 is supported; failed speculative authentication is omitted so the
  driver retries explicitly. Speculative SHA-256 may be declined; explicit SHA-256 and
  X.509 authentication are unsupported. No SHA-256-to-SHA-1 conversion is attempted.
- Use `directConnection=true&retryWrites=false` with explicit SCRAM-SHA-1 and appropriate TLS.
  Do not configure replica-set/load-balanced mode, compression or explicit consistency metadata.
- Frontend/backend TLS enforce certificate and hostname validation; no insecure bypass or mutual TLS.
- On 2.6/3.0, cursor IDs are proxy-owned mappings and batches may be buffered to avoid
  the legacy single-document cursor-close rule. Namespaces, documents and total limits
  are preserved. On 3.2/3.4/3.6, native IDs and batches are retained. Cross-pool continuation requires
  the same authenticated username/authSource and namespace on the same proxy process.
  Originating disconnects invalidate cursors; use TCP affinity and deliberate tool-level recovery.
- No sessions, backend topology addresses or optional modern capabilities are advertised.
  Compression, exhaust, checksum and unsupported flags are rejected.

## 8. Migration readiness checklist

Before a customer migration:

1. Verify the exact migration tool/driver, authentication settings, source permissions and TLS.
2. Exercise discovery, counts, type probes, partition planning, multi-batch copying and
   early cursor disposal with representative collections and filters.
3. Check preparation fallbacks: the `$collStats` aggregation existence probe is rejected,
   while native `collStats`, `listCollections` and `listIndexes` are supported.
   A tool must actually use a supported path; the proxy does not choose a fallback for it.
4. Check partitioning: filtered/projected `$match`/`$sample`/`$project` pipelines remain
   unsupported; even unfiltered `$sample` is unavailable on 2.6/3.0. Use numeric `$type`
   codes for those older sources. Supported range reads do not certify every automatic partitioner.
5. Verify the destination receives writes and index/collection operations directly.
6. For online migration, separately validate the secondary's CDC features and history,
   all-writer dual-write coverage, retained start checkpoint, replay of inserts/updates/deletes,
   overlap handling and final mirror/delta catch-up.

Offline source copying is the intended use case. Compatibility of the supported read
fragments is verified; the complete original `JobType.MongoDriver` workflow and its
preparation/fallback behavior still require application-level validation.

## 9. Errors and recovery

| Error | Meaning |
|---|---|
| 115 | Unsupported command, option, operator or semantics. |
| 9 | Malformed shape/value, namespace or protocol envelope. |
| 43 | Missing cursor or wrong cursor identity/namespace. |
| Native backend error | Allowed request failed on the source; native details retained. |

Unsupported operations are not replaced with success or empty results. There is no
automatic cursor reopening or authenticated backend reconnection after interruption.

## 10. Read-only legacy proxy support assessment

Use this gateway for the supported legacy-source baseline reads, not as a destination,
write mirror or change-stream endpoint. Validate tool-specific preparation and copying
against the checklist above; online delta capture belongs to the separate newer-secondary
workflow.

Related setup and tests:

- [Migration workflow and connection strings](README.md)
- [Integration tests](test/LegacyMongoProxy.Tests/IntegrationTests.cs)
- [MongoDB 2.6/3.0 integration tests](test/LegacyMongoProxy.Tests/Pre32IntegrationTests.cs)
- [Inventory acceptance cases](test/LegacyMongoProxy.Tests/InventoryCases.cs)
- [Disposable legacy-server test harness](tools/Test-Legacy.ps1)
- [Dual-write proxy and source-version requirements](https://github.com/sandeepsnairms/AzDocumentDB_Proxy_WithDualWrites#mongodb-version-compatibility)

Additional commands should be approved from concrete migration-tool requests and tested
against the real legacy versions. Commands used on the newer secondary or destination
are not automatically requirements for this read-only source endpoint.

Protocol references: [MongoDB legacy wire opcodes](https://www.mongodb.com/docs/manual/legacy-opcodes/)
and [MongoDB authentication specification](https://github.com/mongodb/specifications/blob/master/source/auth/auth.md).

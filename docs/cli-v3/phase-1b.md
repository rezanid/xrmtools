# Phase 1B — shared request-scoped Dataverse metadata

Phase 1B adds a Runtime-owned metadata boundary for SQL planning and selected
Explorer and choice operations. CLI and backend adapters still own hosting and
protocol concerns; no new assembly or public CLI syntax was introduced.

## Findings and architecture

Before this phase, Explorer metadata was retrieved by
`ExplorerTableMetadataReader`, which issued Dataverse Web API requests,
deserialized metadata DTOs and projected them into `ExplorerTableMetadata`.
SQL CLI and backend planning used separate metadata, date-behavior and string
length delegates. SQL planning already deduplicated source tables, but its
ordinal table-name key could fetch the same logical table twice when casing
differed. SQL metadata reads also requested broad table projections when a
query referenced only a few columns. Date/time behavior, string lengths and
choice labels used separate specialized requests. This made the dependencies,
projection rules and reuse policy specific to each adapter.

`XrmTools.Runtime/Metadata/DataverseMetadataSession` is the shared boundary.
It depends on `XrmTools.Connections` through the new
`IDataverseRequestSender`; the CLI composes the sender and session for each
operation. The intended direction is `CLI -> Runtime -> Connections`, with no
Runtime dependency on Visual Studio, CLI hosting or backend wire types. It
reuses the existing `ExplorerTableMetadata` model instead of introducing a
parallel SQL metadata model.

The internal typed API supports:

- Table definitions with entity set and primary ID names, attribute types and
  optional relationships.
- Date/time behaviors and string maximum lengths, optionally filtered to
  named attributes.
- Choice options for a specific table, column and metadata type.

`DataverseTableProjection` distinguishes SQL and Explorer projections,
relationship requirements and attribute selections. SQL planning requests
only referenced attributes and requests relationships only for joins or
EXISTS. Wildcards request all attributes. Date and string metadata remain
separate narrow requests instead of expanding every table response. This
avoids inflating payloads for queries that do not use those semantics.

## Request lifetime, reuse and migration

A session is constructed with the selected `EnvironmentProfile`, request
sender and operation cancellation token. Its typed caches are allocated only
when used and live only for that session. Cache keys compare logical table and
attribute names case-insensitively and include the projection, so a narrow
response cannot satisfy a broader request. Identical concurrent reads share a
`Lazy<Task<T>>`; failed or canceled tasks are removed so a later attempt can
retry. The first request resolves and pins the authenticated principal for
subsequent requests. Dataverse pagination links are followed only when they
remain on the selected organization authority.

The session is used by SQL CLI planning, validation, translation and execution
preparation; backend SQL planning and code-generation planning; and the
shared Explorer table reader and choice-option retrieval. Existing long-lived
language-server and Explorer caches were not replaced. FetchXML and OData
language-service metadata paths, public metadata commands, registration and
generation engines remain for later phases. Legacy delegate-based SQL helper
overloads remain for existing test and preloaded-metadata paths; production
CLI/backend calls use the session boundary.

No global, persistent or cross-operation cache was added. Every request still
uses the explicitly selected profile and Connections authentication path.
Invalid SQL syntax and supported offline validation still avoid metadata
requests. Cancellation is propagated through the request sender, response
stream and deserialization.

## Performance

All measurements used synthetic metadata and simulated HTTP responses; no
Dataverse environment was contacted. The machine was Windows 11
`10.0.26300.9974`, .NET SDK `11.0.101`, runtime `11.0.1`, ARM64. BenchmarkDotNet
used the in-process toolchain because its normal process toolchain did not
recognize .NET 11. SQL before/after runs used 8 warm-ups and 15 measured
iterations. The table shows mean / median / P95 / allocated KB per operation.

| Path | Before | After |
|---|---:|---:|
| CLI planning — simple | 204.5 / 203.7 / 210.2 us / 32.44 KB | 206.1 / 207.51 / 215.0 us / 26.77 KB |
| Backend planning — simple | 122.8 / 121.9 / 129.0 us / 30.70 KB | 114.2 / 114.51 / 118.7 us / 24.04 KB |
| CLI planning — parameterized join | 232.9 / 234.0 / 246.5 us / 47.56 KB | 231.1 / 228.44 / 255.5 us / 50.25 KB |
| Backend planning — parameterized join | 138.7 / 139.1 / 140.9 us / 47.67 KB | 136.6 / 136.73 / 138.8 us / 50.28 KB |
| Planning through first page — simple | 342.6 / 344.3 / 352.3 us / 66.99 KB | 322.3 / 322.71 / 333.0 us / 59.20 KB |
| Planning through first page — parameterized join | 376.3 / 377.4 / 381.8 us / 101.89 KB | 380.8 / 381.30 / 397.1 us / 104.56 KB |
| Planning through first page — repeated join | 386.5 / 386.6 / 393.6 us / 108.45 KB | 379.5 / 379.35 / 390.7 us / 108.57 KB |
| Planning through first page — self-join | 368.0 / 367.4 / 379.4 us / 88.70 KB | 359.1 / 358.37 / 368.7 us / 89.94 KB |

Simple-query planning reduced allocations and first-page mean latency. Joined
planning remained broadly flat in CPU time; the parameterized-join first-page
mean was 1.2% higher and P95 4.0% higher, while allocations were 2.6% higher.
CLI/backend joined-planning allocations were about 5.5% higher than baseline.
These are modest but measurable costs; the repeated-join first-page result
remained flat in allocations and improved slightly in latency. They should be
watched in subsequent migrations rather than hidden by the projection gains.

Cold startup used the Release apphost directly, with 3 warm-ups and 25 fresh
process launches. Mean / median / P95 was **67.431 / 65.650 / 77.254 ms**
before and **54.766 / 54.831 / 58.162 ms** after. Startup varies between runs;
the final run still improved against the recorded baseline.

The matched Explorer metadata read benchmark used full metadata projections
with 10, 100 and 500 attributes. The 100-attribute case measured
90.55 us mean / 92.16 us P95 / 101.64 KB before, and 90.87 us mean /
91.09 us P95 / 106.52 KB after. At 500 attributes it measured
459.37 us / 481.86 us / 465.50 KB before and, on the repeated final run,
477.23 us / 502.26 us / 470.40 KB after. The final 10-attribute run was
13.19 us mean / 13.64 us P95 / 23.29 KB, versus 13.55 us /
14.58 us / 18.41 KB before. These results show roughly flat large-projection
CPU cost and a consistent 4.8–4.9 KB allocation increase; the small sample
has little absolute latency impact but warrants monitoring.

SQL metadata projection is substantially narrower than the old full-table
read. At 500 synthetic attributes, a full SQL metadata response was 151,188
bytes; selecting one attribute returned 378 bytes (99.75% less payload).
This is a projection comparison, not a like-for-like CPU comparison. The
final one-column read measured 3.38 us mean / 3.38 us median / 3.40 us P95 /
8.57 KB, compared with 541.80 us / 539.95 KB for the prior full-table
baseline. Current full Explorer reads remain intentionally broad.

One-operation SQL request counts and response payloads after the migration:

| Scenario | CLI | Backend |
|---|---:|---:|
| Simple / simple parameterized | 1 request / 146 bytes | 1 / 146 bytes |
| Parameterized join / repeated join / case-variant join | 2 / 927 bytes | 2 / 927 bytes |
| Self-join | 1 / 683 bytes | 1 / 683 bytes |
| Date behavior | 2 / 303 bytes | 2 / 303 bytes |
| String length | 2 / 196 bytes | 2 / 196 bytes |
| Repeated choice projection | 1 / 168 bytes | 2 / 290 bytes |

The previous planner already deduplicated exact-case table references; those
scenarios retain their expected request counts. The case-variant join now
uses two table reads rather than three because logical table names are
case-insensitive. The backend repeated-choice scenario includes one choice
metadata read in addition to table metadata; the repeated reference is served
from the same session. Payload counts are synthetic fixture sizes.

## Tests and packaging

The Release CLI suite passed before implementation with 1,086 tests, 0
failures, 0 errors and 1 skipped. After implementation and the final cache
adjustment it passed with **1,092 tests, 0 failures, 0 errors and 1 skipped**.
The skipped OData corpus test requires the external OASIS XML file.
Deterministic tests cover concurrent reuse, independent-operation isolation,
projection separation, case-insensitive logical names, environment and
identity binding, retry after failures, cancellation, missing metadata,
request counts, offline/invalid SQL behavior, CLI/backend plan parity,
date/string semantics and code-generation planning.

The Release CLI and Runtime built successfully. The VSIX staging target
produced 267 files for each of `win-x64` and `win-arm64`, including CLI,
Runtime, Connections and the bundled .NET 11 runtime. The full VSIX container
also built successfully with Visual Studio Enterprise MSBuild
(`BuildProjectReferences=false`); it was 93,749,757 bytes. Its archive
contained 264 CLI entries for each RID, including all required assemblies and
runtime files. The packaged ARM64 CLI passed version and help checks, the
backend `hello` protocol returned version 1, and OData, FetchXML and SQL
language servers launched and exited cleanly.

Build output contains existing MessagePack `NU1902` and `NU1903` advisories
and nullable warnings in linked FetchXML sources. Dependencies were not
upgraded as part of this phase.

## Remaining work and Phase 1C recommendation

The metadata API is currently internal and intentionally limited to migrated
requirements. Language servers retain their existing longer-lived caches,
and FetchXML/OData do not yet share this request-scoped boundary. The session
adds a small allocation cost for metadata operations; joined SQL planning
and full Explorer projection should be remeasured as more consumers migrate.
There is no live-environment latency or payload measurement.

For Phase 1C, migrate SQL language-service metadata access and then FetchXML
and OData bindings selectively, preserving each service's existing cache
lifetime and UI responsiveness. Add parity tests and projection/request
count benchmarks per consumer before removing its old retrieval path. Keep
public metadata commands and cross-request caching out of that migration.

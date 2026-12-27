# Phase 1H: Runtime metadata application boundary

## API and ownership

`XrmTools.Runtime.Metadata.DataverseMetadata.OpenSession` accepts a
`DataverseEnvironmentConnection` and an operation-lifetime cancellation
token and returns `IDataverseMetadataSession`. The connection binds an
`EnvironmentProfile`, authenticated request sender, and the profile's
revision from an `AuthenticationRevisionStore`. The caller owns the sender,
the store, and the cancellation source and must keep them alive until the
operation finishes.

```csharp
var connection = new DataverseEnvironmentConnection(profile, sender, revisions);
var metadata = DataverseMetadata.OpenSession(connection, cancellationToken);
var table = await metadata.GetTableAsync(
    "account", DataverseTableProjection.SelectedColumns(["name"]));
```

The public operations cover table catalogs, projected table metadata,
column details, date behaviors, string lengths, and choice options. A
`DataverseChoiceKind` avoids exposing Dataverse's wire metadata type names;
choice discovery is also available when the type is not known. Table,
column, relationship, key, catalog, and choice results are typed data, not
HTTP or serializer models. The pre-existing shared Explorer data records were
renamed to neutral Dataverse metadata names rather than copied or converted.
Treat the returned arrays and dictionaries as read-only; a session may return
the same objects for equivalent requests.
The source-linked .NET Framework Core copy remains internal; Runtime exports
the public copy so applications referencing both assemblies do not see two
public types with the same names.
Table catalogs, column details, and choice-type discovery are not cached by
the session; choice options and the other projected reads use the existing
operation-local caches.

`SelectedColumns` loads the planning-oriented column fields for all columns
or a named subset, optionally with one-to-many and many-to-one relationships.
`Descriptive` loads labels, descriptions, and relationships without keys.
Phase 1H.1 replaces its original adapter-dependent variants with a consistent
requirement-based selection; adding many-to-many relationships no longer
changes attribute fields. SQL's additional derivation and readability fields
are specified by its adapter. See `phase-1h-1.md` for the immutable projection
model and updated measurements. `Full`
loads the detailed table, columns, relationships, and keys, optionally
including the extended attribute type. These are explicit selections, not
editor-specific API names. Normalized equivalent selections share work
within one session, while different selections remain separate.

The CLI, backend, and language services use this boundary for the migrated
operations. The former OData-only session interface was removed. OData CSDL
and alternate-key parsing remain internal to Runtime and are consumed by the
CLI's OData language service; they are not yet a general-purpose public
schema API. SQL planning, parser helpers, and some legacy Explorer and OData
paths also still use internal Runtime types. The existing production friend
assembly is therefore retained, rather than exposing wire models or editor
algorithms merely to remove it. Connections owns authentication and HTTP;
Runtime's public metadata methods do not expose HTTP messages, serializers,
cache controls, or LSP concepts. No additional shipped assembly, shared
metadata cache, persistent metadata cache, or public CLI command was added.

## Lifetime and identity

A session belongs to one environment, one authentication revision, and one
logical operation. It captures a stable revision on creation, pins the first
known principal, and rejects an unknown principal. Session creation attempts
to recover an interrupted revision mutation; an active mutation must finish
before a session can be opened. Its lifetime token cancels
all its operations; callers needing independent cancellation must open
independent sessions. A changed or in-progress revision makes an old session
unusable: open a new session after resolving the current profile and
authentication. Cached hits and completed asynchronous metadata operations
are checked against the captured revision, so old in-flight work cannot
become usable in a new revision's cache. The existing language-server
environment and document checks continue to guard editor publication.

The sender must itself respect authentication revisions, invalidate its
token leases and reject mismatched principals; `BackendConnections` does so.
Independent hosts must use the same Xrm Tools data directory and a
revision-aware sender and authentication/profile lifecycle. `DataverseWebApi`
implements the sender interface without adding token caching, but cannot make
an arbitrary token provider revision-aware. A provider with its own cached
leases must invalidate them when the revision changes. All participating
authentication and profile mutations must advance the same revision.

Repeated calls do not perform authentication, disk opens, or HTTP requests on
a warm session cache hit. Revision checks are mapped-memory reads; mapping
initialization, authentication changes, and profile verification can perform
I/O. The language servers' existing outer caches remain responsible for warm
editor requests. There is no cross-session metadata reuse.

Phase 1G's limitations remain: external changes that do not participate in
the revision protocol are not immediately detectable, nor are server-side
permission changes under an unchanged principal. A change after the final
check can race transport delivery; no distributed delivery lock is added.
Already-sent HTTP requests cannot be recalled. The revision directory must
not be replaced while in use. Unix locking is advisory and filesystem and
non-Windows behavior remain subject to the limitations documented in
`phase-1g.md`.

## Validation and measurements

The Release CLI suite passed 1,135 tests, with one optional published OData
ABNF corpus test skipped. It includes public-boundary shape checks,
projection and request-count parity, cancellation, separate revision-store
observers, interrupted-mutation recovery, unchanged-identity renewal, environment isolation, stale
in-flight responses including a revision change during body parsing, and
the existing cross-process and language-server identity tests. A separate
non-friend executable compiled against the public Runtime and Connections
projects and exercised a metadata read, cache hit, and invalidated session.
These are synthetic checks; no live Dataverse account was available.

The actual VSIX CLI staging target and `Test-Payload.ps1` passed for both
`win-x64` and `win-arm64`. The full VSIX project build is blocked by the
pre-existing duplicate `EnvDTE`/`Microsoft.VisualStudio.Interop` references
in the web-resource template project, as independently characterized in
`phase-1g.md`. `XrmTools.Core` and the VSIX `Compile` target succeeded after
generating WPF sources with project-reference builds disabled; the latter
build still fails on missing template output-group targets. A complete VSIX
container and an installed-editor test remain unverified. Restore continues
to report existing MessagePack advisories.

Measurements were taken on Windows 11 ARM64, .NET SDK 11.0.101 and runtime
11.0.1. The pre-refactor baseline and revised code used BenchmarkDotNet
0.15.8, Release, in-process short jobs, one launch, three warmups and six
measurement iterations. The baseline uses the original internal session;
the after session benchmark uses the public revision-bound API. In the
projection benchmark, the after path also includes revision-aware
`BackendConnections` and connection construction; no mapping is opened
inside a measured operation. The synthetic sender returns identical payloads.

| Operation | Baseline mean | After mean | Baseline allocation | After allocation |
| --- | ---: | ---: | ---: | ---: |
| Session construction | 16.27 ns | 19.55-21.20 ns | 184 B | 200 B |
| Completed session cache hit | 41.66 ns | 50.67-59.41 ns | 96 B | 96 B |
| Cold selected-column lookup | 2.830 us | 2.919-2.998 us | 8,160 B | 8,232 B |
| Two distinct projection misses | 5.748 us | 5.588-5.886 us | 16,016 B | 16,144 B |
| Eight concurrent equivalent misses | 13.270 us | 14.130-21.611 us | 14,323 B | 14,458-14,463 B |
| Selected column, 100-column fixture | 3.322 us | 3.573-3.716 us | 8.45 KB | 8.58 KB |
| Full table, 100-column fixture | 89.217 us | 92.183-92.972 us | 106.40 KB | 106.52 KB |
| Warm OData nested completion, 100 entities | 208.4 ns | 201.8-234.2 ns | 240 B | 240 B |
| Cold Runtime OData schema, 100 entities | 641.8 us | 662.9-670.7 us | 1,232,076 B | 1,232,090 B |

These are short synthetic runs, not production latency guarantees. The
revision-bound cache hit adds about 9-18 ns without extra allocation. The
selected-column operation adds about 0.25-0.39 us and 0.13 KB in this fixture;
the full-table confidence intervals and OData load measurements vary. The
concurrent-miss result varied substantially between runs; a third isolated
run measured 16.77 us. These runs do not establish a precise latency change.
The equivalent-concurrent-miss benchmark asserts one metadata request and the
two-projection benchmark asserts two, before and after. The projection
fixture observes one metadata request per cold read.

The existing in-memory LSP fixture measured 1,000 warm completions per run,
including client and server allocation. With revisions enabled, SQL measured
p50 0.175-0.185 ms, p95 0.378 ms, and 87,631-87,666 B/op; FetchXML measured
p50 0.188-0.189 ms, p95 0.351-0.354 ms, and 106,486-106,489 B/op. OData
measured p50 0.536 ms, p95 0.761 ms, and 162,971 B/op. Each run observed one
metadata load including warmup and no warm-path reloads. Phase 1G's
same-machine baseline ranges are documented in `phase-1g.md`; the tests are
subject to JIT, run-order, and scheduling noise.

To reproduce the core checks from the repository root:

```powershell
dotnet build src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore
dotnet run --project src\XrmTools.Cli\Benchmarks\XrmTools.Cli.Benchmarks.csproj -c Release -- --filter '*MetadataSessionOverheadBenchmarks*' '*MetadataReadBenchmarks*' '*ODataMetadataRetrievalBenchmarks*' --job short --inProcess --warmupCount 3 --iterationCount 6 --launchCount 1
```

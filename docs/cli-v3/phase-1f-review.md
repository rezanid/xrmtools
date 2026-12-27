# Phase 1F — Independent CLI and Runtime architectural review

## Executive conclusion

Phases 1A–1E established the intended dependency direction and are not an
architectural dead end. `XrmTools.Cli` composes typed Runtime services,
`XrmTools.Runtime` depends on `XrmTools.Connections`, and no Runtime project
file references the CLI or VSIX projects. The request-scoped metadata
session, narrow projections and editor-process caches are generally coherent
with the roadmap.

The result is ready for public contract work if one correctness gap is
closed first: cache entries are not keyed by authenticated identity. The
remaining metadata migrations should not precede the public contract
unnecessarily. Public metadata commands and MCP use need a stable Runtime
facade; internal interfaces and source linking are sufficient for the current
executable and VSIX, but not for independent host distribution.

Shared or persistent metadata caching should be delayed. There is no
measured benefit that justifies cross-request or disk caching now. The
existing separate process-local caches already satisfy editor responsiveness,
and standalone CLI processes have no cross-request cache to share.

## Scope and evidence

This review inspected the implementation, not only the migration reports.
Primary evidence includes:

- `src/XrmTools.Cli/Runtime/Metadata/DataverseMetadataSession.cs`
- `src/XrmTools.Cli/Runtime/Metadata/IDataverseMetadataSession.cs`
- `src/XrmTools.Cli/Runtime/Metadata/IDataverseODataMetadataSession.cs`
- `src/XrmTools.Cli/Runtime/Metadata/DataverseTableProjection`
- `src/XrmTools.Cli/Cli/OData/ODataMetadataCache.cs`
- SQL, FetchXML and OData language-server cache construction
- `src/XrmTools.Cli/Cli/CliComposition.cs`
- `src/XrmTools.Cli/Cli/BackendServer.cs`
- `src/XrmTools.Cli/Cli/BackendConnections.cs`
- `src/XrmTools.Cli/Cli/ExplorerTableMetadataReader.cs`
- the CLI and Runtime project files
- the VSIX language clients and backend client
- all Phase 1A–1E reports

The review distinguishes confirmed implementation facts from hypotheses.

## 1. Architecture and responsibilities

### Confirmed

The assembly boundary is aligned with the roadmap:

- `XrmTools.Cli` references `Runtime` and `Connections`.
- `Runtime` references only `Connections`, plus selected source-linked Core
  SQL and metadata models.
- `Runtime` does not reference CLI, VSIX or private backend types.

Evidence: `src/XrmTools.Cli/Cli/XrmTools.Cli.csproj` and
`src/XrmTools.Cli/Runtime/XrmTools.Runtime.csproj`.

Composition is appropriately concentrated in `CliComposition` and
`BackendServer`. Profiles, authentication and HTTP sending remain with
Connections or `BackendConnections`. SQL planning, table projections,
metadata deserialization and OData CSDL parsing are in Runtime.

Editor transport and presentation remain in the CLI. SQL, FetchXML and OData
language servers own RPC framing, cache lifetime and completion-specific
presentation. This is the right package boundary for the current executable.

The process boundaries are useful:

- standalone CLI commands create one operation-local metadata session;
- the persistent VSIX backend process owns `BackendConnections` and auth
  token reuse;
- each SQL, FetchXML and OData VSIX language client starts a separate
  stdio server process;
- no metadata cache is shared between those separate processes.

Evidence: `CliBackendClient.cs`, `SqlLanguageClient.cs`,
`FetchXmlLanguageClient.cs`, `ODataLanguageClient.cs`, and the cache
construction in each language-server `RunAsync` method.

The persistent backend is not a metadata-cache host today. It owns
`BackendConnections` token sessions and creates a request-local
`DataverseMetadataSession` for SQL planning. The language servers are separate
process-local cache owners.

### Remaining CLI responsibilities

The CLI still owns responsibilities that can remain here during the next
contract phase:

- command binding and stdout/stderr policy;
- private backend JSON protocol and named-pipe transport;
- LSP protocol and editor presentation;
- profile-store and command hosting;
- OData execution orchestration;
- FetchXML execution and output formatting.

The linked OData and FetchXML source files in
`XrmTools.Cli.csproj` are the clearest migration debt. The CLI project links
parser/execution/export code from `XrmTools.Core` and `XrmTools` rather than
referencing those assemblies. This is deliberate to avoid loading the
.NET Framework VSIX assembly, but it is source-sharing, not a typed Runtime
ownership boundary.

SQL planning is in a better state. `SqlPlanningService` and
`SqlQueryService` use typed Runtime models and the CLI/backend both compose
a `DataverseMetadataSession`.

### Confirmed issues

1. **Runtime metadata APIs are internal.**
   `IDataverseMetadataSession`, `DataverseMetadataSession`,
   projections and metadata DTOs are internal or use
   `InternalsVisibleTo`. This is sufficient for the CLI executable and tests,
   but it prevents MCP or a separately distributed host from consuming
   Runtime through a stable public API.

   This is not a defect in the current executable. It becomes a roadmap issue
   before MCP/public metadata operations are introduced.

2. **One extra OData interface is unnecessary.**
   `IDataverseODataMetadataSession` extends
   `IDataverseMetadataSession` and is only consumed by
   `CliComposition.CreateMetadataSessionAsync`. The session already exposes
   both sets of methods as a concrete internal class.

   Removing it would reduce interface surface. It is not a performance or
   correctness issue.

3. **The projection type is combination-based rather than semantic.**
   `DataverseTableProjection` uses SQL/SQL-editor/FetchXML booleans and
   separate relationship and attribute flags. It is understandable, but each
   new consumer risks another boolean or cache-key branch. An enum-based
   projection kind with explicit fields would scale better, but there is no
   current correctness or allocation problem.

### Hypothesis

The CLI executable should remain the composition and protocol host for MCP.
The MCP tools can call Runtime services directly rather than making MCP
another assembly. A separate public Runtime assembly is unnecessary unless
MCP or another host is deployed outside `xrmtools.dll`.

## 2. Metadata architecture

### Cross-consumer comparison

**SQL**

- Narrow SQL projection for referenced attributes.
- SQL-editor projection for the language server.
- Separate date, string-length and choice requests.
- Request-session reuse for repeated joins and concurrent equivalent reads.
- Relationship expansion only when joins or EXISTS require it.

**FetchXML**

- FetchXML-specific table projection.
- Relationship and many-to-many projection fields.
- Choice and date behavior use Runtime.
- The long-lived FetchXML LSP cache owns environment lifetime.

**OData**

- CSDL retrieval and parsing are in Runtime.
- OData alternate keys and column details are separate narrow requests.
- Choice retrieval uses a two-stage type lookup and typed-option request.
- CSDL semantics and completion remain CLI-owned.
- The OData LSP owns all long-lived cache entries.

**Explorer**

- Explorer table reads use Runtime projections in
  `ExplorerTableMetadataReader.ReadAsync`.
- Catalog listing has both a legacy direct helper and a Runtime helper.
- `explorer.solutions`, table children and filtered table lists are still
  implemented by direct paged CLI metadata code.

### Confirmed duplication and obsolete paths

Phase 1E removed the production OData direct CSDL, alternate-key and column
detail loaders. The remaining direct `ListTableSuggestionsAsync` helper in
`ExplorerTableMetadataReader` is used only by benchmark/test characterization
and historical comparison; production code uses `ListAsync`, `ListSolutionsAsync`
and the Runtime catalog helper. It can remain as a benchmark control, but it
must not be retained as a second production architecture.

The remaining repeated transformations are presentation conversions:

- Runtime `DataverseChoiceOption` -> CLI `DataverseChoiceOptions` ->
  `QueryCompletion`.
- Runtime `DataverseTableCatalogItem` -> CLI
  `DataverseTableSuggestion`.
- Runtime `ExplorerTableMetadata` -> language-server completion records.

These conversions are small and at the correct presentation boundary. No
evidence supports moving LSP or CLI completion types into Runtime.

### Redundant retrieval hypothesis

OData choice loading currently performs a type lookup and then a typed option
lookup. Repeated choice references within the OData cache are deduplicated,
but the first cold lookup always can require two HTTP requests. This is
potentially avoidable if the Dataverse table projection already contains
`AttributeType` or if a single compound metadata request is accepted.

The same information is not currently available in CSDL, and combining
requests could increase payloads for choices that are not used. This should
be benchmarked only if a cold-choice request count is identified as a real
editor regression. It is not a present defect in SQL or FetchXML, whose
table projections already carry the needed Dataverse type.

## 3. Caching strategy

### In-memory cache ownership

`ODataMetadataCache<TKey,T>` is used by SQL, FetchXML and OData language
servers. It is accessed by the serialized dispatcher and owns:

- successful entries for 10 minutes;
- failed/incomplete refresh behavior for 15 seconds;
- sign-in retry behavior;
- last-good values;
- fixed capacity of 8 or 128 by cache type;
- 30-second refresh cancellation.

Evidence: `ODataMetadataCache.cs` lines 28–58 and cache construction in
`SqlLanguageServer.cs`, `FetchXmlLanguageServer.cs`, and
`ODataLanguageServer.cs`.

`ODataMetadataCache` is intentionally a CLI editor cache. It is not in
Runtime and is not shared between processes. This preserves the language
server cache-lifetime choices.

`DataverseMetadataSession` has separate request-lifetime caches:

- table projection;
- date behaviors;
- string lengths;
- choices.

Each cache is lazy and case-insensitive for logical names. Failed and
canceled tasks are removed. The session dies with the operation or LSP cache
loader task. It does not create process-wide metadata state.

`BackendConnections` caches access tokens, keyed by `EnvironmentProfile`, for
the lifetime of the persistent VSIX backend process. It is not metadata.

Standalone CLI commands create a new session and have no cache across process
invocations.

### Confirmed correctness gap: identity isolation

The long-lived `ODataMetadataCache` key is derived from
`ODataEnvironment` (name and organization URL), table, column or projection.
It does not include the authenticated principal or an identity revision.

The Runtime session pins an expected principal for its lifetime, and
`BackendConnections` detects identity changes during sends, but the cache
outside Runtime can publish a previously loaded value without resolving or
checking identity again.

This is a real isolation flaw in the cache contract, not just a theoretical
cross-environment issue:

- choice labels can be locale/user-sensitive;
- metadata visibility can differ;
- profile sign-out/sign-in in the same organization can leave the cache key
  unchanged;
- environment switching to a different URL is isolated;
- switching environment name with the same URL is isolated by the tuple but
  may retain duplicate entries.

Metadata itself is largely organization-level, so the practical risk may be
small. It is still unacceptable to claim identity isolation if cache keys
omit identity. Closing this gap is lower complexity than introducing a new
cache system.

### Shared in-memory caching

No shared in-memory cache should be introduced now.

Reasons:

- separate editor language-server processes would not share it;
- standalone CLI processes would not share it;
- the VSIX backend does not currently own LSP cache data;
- no benchmark shows repeated cold HTTP metadata as the dominant editor cost;
- invalidation and account switching are not fully specified.

A process-local shared cache could be justified later if one backend or
MCP host owns multiple operations and live traces show repeated catalog,
CSDL or table reads. It should not precede identity-aware cache keys and
explicit refresh semantics.

### Persistent caching

Persistent caching is not recommended now or at this roadmap stage.

It would require:

- organization and identity/locale/permission-aware keys;
- stale and schema-change policy;
- explicit invalidation or refresh;
- disk I/O and serialization;
- account/tenant migration handling;
- tests across restart and VSIX/CLI processes.

The Phase 1D and 1E benchmarks show that warm editor completion and
request-scoped HTTP reuse matter more than cache disk complexity. No
live-environment evidence demonstrates that cold process startup or repeated
standalone CLI invocations are dominated by metadata retrieval.

Recommendation: delay persistent caching until public metadata commands or
MCP expose cold-start workload, and only if measured HTTP latency and payload
downloads justify it.

### Complexity not justified

The `Task.Run` wrapper in `ODataMetadataCache.Start` is not conclusively
shown to improve responsiveness. It can offload cache loads but adds async
and thread-pool behavior. Removing it would be an optimization hypothesis,
not a proven fix. Retain it unless profiling shows it contributes measurable
delay or allocation.

Likewise, the request-scoped `ConcurrentDictionary`/`Lazy<Task<T>>` remains
appropriate. Phase 1B.1 measured a 52% isolated cache-hit allocation
reduction and found no benefit from replacing the design.

## 4. Performance

### What is well measured

The reports establish:

- matched SQL and metadata request counts;
- narrow table and FetchXML payload reductions;
- in-process P95 and allocations;
- independent process allocation/latency checks for the Phase 1D anomaly;
- realistic 100/500 entity CSDL synthetic payloads in Phase 1E;
- exact OData and FetchXML editor-output parity tests.

The benchmark work has improved substantially. It avoids overclaiming
results after the Phase 1D execution-order findings.

### Blind spots

Confirmed blind spots:

- no live Dataverse latency or response variability;
- no high-sample post-Phase1E end-to-end cache hit/miss trace;
- no process-wide 100/500 entity allocation measurement with warm and cold
  environment switches;
- no matched cold CLI startup after all metadata migrations;
- no measured HTTP pagination cost for catalog and alternate-key payloads;
- no measurement of large OData CSDL in separate processes with RPC overhead;
- no memory ceiling for capacity 128 choice/detail caches.

The CSDL benchmark direct/Runtime loader difference is within noise. The
500-entity Runtime result was about 2.3% slower in mean CPU time but only
129 bytes larger in allocations. This is not a reproducible regression.

The warm completion tests perform no HTTP requests. Their value is editor
CPU/allocation quality, not metadata migration network performance.

### Avoidable allocations

No high-impact avoidable allocation is demonstrated today.

Low-risk review items:

- `DataverseTableProjection.Normalize` allocates a set and sorted array for
  every narrow request only in planning paths;
- catalog paging uses `List<T>` then array conversion;
- the OData cache converts LSP table arrays to dictionaries;
- CSDL parsing uses lists and dictionaries, but conversion occurs once per
  cold CSDL load;
- choice type inference performs JSON parsing before typed choice parsing.

None should be optimized before live traces. The normal high-value targets
remain HTTP round trips, narrow projections and warm editor CPU work.

## 5. Roadmap readiness

### Ready now

The following are supported by the evidence:

- proceed to public contract design;
- implement public metadata commands using Runtime metadata operations;
- keep SQL/FetchXML/OData language-server cache ownership where it is;
- keep VSIX private IPC unless public contract work proves a redesign needed;
- avoid another assembly for metadata;
- avoid persistent and cross-process caching.

### Not ready

Before public metadata commands become a stable API:

- define stable, public Runtime service types instead of test-facing internal
  interfaces;
- expose explicit environment, identity and cancellation semantics;
- add explicit metadata refresh semantics;
- add identity-aware cache keys or cache invalidation;
- define pagination and partial-projection behavior in a public contract;
- decide whether public metadata commands return Runtime models or presentation
  adapters.

The public contract can move concurrently with the identity-cache work.
There is no evidence requiring OData/FetchXML execution migration before
metadata command design.

## Ranked recommendations

| Rank | Recommendation | Impact | Complexity | Urgency | Evidence |
|---|---|---|---|---|---|
| 1 | Make cache keys identity-aware and invalidate metadata on sign-in/sign-out or identity revision. | High | Low–medium | High | `ODataMetadataCache` keys only `ODataEnvironment` and projection; `BackendConnections` owns identity tokens. |
| 2 | Define public/stable Runtime metadata operations and explicit environment/cancellation inputs. | High | Medium | High | Runtime metadata types are internal and `InternalsVisibleTo` is CLI/test-only. |
| 3 | Establish the public CLI contract and typed query/metadata operations before public command expansion. | High | Medium–high | High | Candidate syntax remains unresolved in `contract-baseline.md`; execution semantics are still split across adapters. |
| 4 | Consolidate OData metadata cache key and refresh semantics under one cache owner. | Medium | Low | Medium | SQL, FetchXML and OData instantiate the same cache but own separate key/freshness call sites. |
| 5 | Simplify table projection to a semantic enum plus explicit fields and remove the extra OData-only interface. | Medium | Low | Medium | Boolean combinations in `DataverseTableProjection`; interface is used by one composition method. |
| 6 | Remove legacy direct catalog code only after benchmark/test controls are separated and no production caller remains. | Low | Low | Low | Direct catalog helper remains, but it has no production OData/FetchXML/SQL composition use. |
| 7 | Add independent-process LSP/cache benchmarks for CSDL, nested expansion and public metadata operations. | Medium | Medium | Medium | Existing network benchmarks are synthetic and warm RPC allocation remains in-process. |
| 8 | Add persistent cache only after live cold-start evidence and an identity/refresh specification exist. | Medium | High | Deferred | No live benchmark or product requirement demonstrates a benefit. |
| 9 | Replace the OData cache `Task.Run` wrapper only if tracing proves scheduler or allocation cost. | Low | Low | Deferred | No profiling evidence identifies it as a hot or alloc-heavy path. |

## Caching recommendation

**Shared in-memory caching: defer, not abandon.** Preserve the existing
process-local editor caches and request-scoped Runtime sessions. Add shared
in-memory caching only if a future persistent backend or MCP host owns a
single process and repeated live operations prove a benefit.

**Persistent caching: do not implement now.** It adds the most correctness
and maintenance cost with no demonstrated performance payoff.

**Before public caching becomes design work:**

1. fix the identity key/invalidation gap;
2. add explicit refresh and cache diagnostics;
3. measure live HTTP latency and cold standalone process metadata cost;
4. only then decide whether persistent metadata snapshots are justified.

## Recommended milestone sequence

1. **Contract and cache correctness closure**
   - add identity-aware cache keys/invalidation;
   - expose a minimal public/stable Runtime metadata API;
   - remove or fold the redundant OData session interface;
   - keep caches and syntax unchanged until contract decisions are complete.

2. **Public CLI contract v1**
   - define canonical environment, output, parameter and exit-code rules;
   - add metadata discovery commands;
   - implement metadata operations over the public Runtime facade;
   - keep private VSIX/backend protocol changes minimal and tested.

3. **Query execution v1**
   - complete FetchXML/OData execution behind typed Runtime operations;
   - preserve SQL execution/translation behavior;
   - add independent-process smoke and streaming benchmarks.

4. **Out-of-process MCP**
   - expose only a small explicit tool surface;
   - use the same metadata/query services;
   - enforce read-only and destructive policy in the host.

5. **Cache/persistence phase, only if evidence supports it**
   - start with live-workload measurements;
   - test refresh, identity, locale and environment isolation;
   - implement persistent snapshots only for measured cold-start benefits.

This sequence avoids a speculative cache or assembly expansion. It resolves
identity correctness and public API ownership before adding commands and MCP,
where inconsistent boundaries would become visible in every host.

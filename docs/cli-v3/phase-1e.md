# Phase 1E — OData language-service metadata migration

## Architecture and migration

The OData language server previously loaded CSDL, alternate keys and
column metadata through CLI composition delegates backed by a generic HTTP
helper. Choice metadata inferred the attribute type in CLI code and then
constructed a separate Runtime metadata session. Catalog and date behavior
loading used the Explorer and FetchXML-era reader paths.

Phase 1E moves those Dataverse retrieval operations into
`XrmTools.Runtime.Metadata.DataverseMetadataSession`. Runtime now owns CSDL,
alternate-key, column-detail, choice inference and choice-option reads.
The existing CSDL parser and OData-specific presentation models remain in
the CLI: CSDL is parsed in Runtime, while completion, binding, diagnostics,
hover, LSP transport and execution remain outside Runtime.

`ODataMetadataCache<TKey,T>` remains the owner of the OData editor's
long-lived environment/identity-sensitive cache. The language server creates
Runtime metadata sessions only as loader work requires them; it does not
create a session per keystroke. Cache freshness, retries, last-good values,
capacity and environment changes are unchanged. Dataverse table metadata
and CSDL remain distinct: CSDL defines OData entity sets and operations,
while Dataverse entity definitions provide alternate keys, column details,
choices and date behavior.

The narrow OData projection operations are deliberate HTTP requests:

- CSDL: `api/data/v9.2/$metadata`
- Alternate keys: `EntityDefinitions?$select=EntitySetName&$expand=Keys(...)`
- Column details: the existing `DataverseColumnDetails.Select` projection
- Choice type: `?$select=AttributeType`, followed only when needed by the
  matching state/picklist/status/multiselect metadata endpoint
- Catalog and date behavior reuse the existing Runtime catalog and date
  projections

No competing persistent cache or cross-request cache was added.

## Migrated and remaining paths

Migrated in this phase:

- OData CSDL loading
- OData alternate-key loading
- OData column detail/hover loading
- OData choice-type inference and choice-option loading
- OData catalog loading
- OData date-behavior loading

Remaining intentionally outside this migration:

- OData LSP cache policy and RPC serialization
- CSDL parsing and semantic binding/completion internals
- OData execution request building
- Persistent or cross-request metadata caching
- FetchXML and SQL consumer behavior

## Benchmarks

The pre-change component baseline used BenchmarkDotNet 0.15.8 and the
in-process .NET 11 toolchain with 8 warm-ups and 30 measured iterations.
No live Dataverse environment was used.

### Component benchmark, 100 / 1,000 entity sets

| Scenario | Pre-change or first baseline | Post-change |
|---|---:|---:|
| CSDL parse/index | 1.060 ms / 1.900 MB; 27.870 ms / 18.048 MB | 1.031 ms / 1.903 MB; 25.415 ms / 17.619 MB |
| Warm `$select` completion | 2.292 us / 14,432 B; 2.237 us / 14,432 B | 2.249 us / 14,432 B; 2.296 us / 14,432 B |
| Cached `$select` completion | 1.854 us / 13,096 B; 1.881 us / 13,096 B | 1.912 us / 13,096 B; 1.938 us / 13,096 B |
| Cached schema binding | 455 ns / 0 B; 453 ns / 0 B | 443 ns / 0 B; 445 ns / 0 B |
| Validated `$select` completion | 2.252 us / 14,432 B; 2.319 us / 14,432 B | 2.309 us / 14,432 B; 2.328 us / 14,432 B |
| Nested expansion | Not in initial baseline | 1.691 us / 13,064 B; 1.767 us / 13,064 B |
| Operation parameter completion | Not in initial baseline | 406 ns / 1,176 B; 400 ns / 1,176 B |
| Five repeated synthetic edits | Not in initial baseline | 3.005 us / 9,680 B; 3.008 us / 9,680 B |

The additional nested-expansion, operation and repeated-edit cases only
exist in the post-change benchmark fixture, so they have no before measurement.
They validate semantic paths and report P95 in the benchmark configuration.
The CSDL and `$select` differences are small relative to benchmark noise.
There is no verified completion-allocation improvement attributable to the
loader migration; the parser and completion implementation are unchanged.

### Synthetic HTTP metadata retrieval

A focused baseline benchmark compared a direct CSDL HTTP read with the
Runtime metadata session. Both read identical CSDL and one synthetic response
per operation.

| Loader | Mean | P95 | Allocated |
|---|---:|---:|---:|
| Direct legacy loader | 8.551 us | 9.010 us | 108.59 KB |
| Runtime metadata session | 8.483 us | 8.577 us | 109.05 KB |

Mean and P95 are statistically near-identical. Runtime adds about 460 bytes
of allocation per synthetic operation, consistent with session construction,
and makes the same HTTP request count and receives the same payload. This
is a structural migration cost, not a measured warm-editor cache benefit.

### Opt-in LSP process sample

The matched opt-in LSP probe before and after production migration reported:

| Scenario | Before | After |
|---|---:|---:|
| Process start through initialize | 174.794 ms median / 235.142 ms P95 | 123.901 ms median / 271.688 ms P95 |
| First completion | 18.648 ms median / 24.363 ms P95 | 13.811 ms median / 28.960 ms P95 |
| Warm 100-column completion | 0.904 ms median / 1.214 ms P95 | 0.975 ms median / 1.320 ms P95 |
| Warm client + server allocation | 162,989 B/op | 162,896 B/op |

The in-process warm and first-completion samples are sensitive to JIT state,
execution order and RPC scheduling. No measured warm-cache HTTP requests occur
in these editor-only operations. The allocation result is effectively
unchanged (-93 B/op, about -0.06%). Median startup and first completion moved
in opposite directions across P95, so no broad latency improvement is claimed.

Following the Phase 1D benchmark-anomaly lessons, no performance conclusion
is based on in-process allocation results alone. Independent process runs,
cache-state checks and exact completion behavior remain preferable for future
HTTP/LSP performance claims.

### Realistic 100 / 500 entity CSDL benchmark

The synthetic retrieval benchmark was expanded to include hundreds of entity
types, 25 properties per entity, navigation properties, 20 bound-style action
and function fixtures, and entity-set operations. Payload sizes were
146,025 bytes for 100 entities and 706,824 bytes for 500 entities. Each cold
direct/Runtime loader issued exactly one CSDL HTTP request and downloaded the
same payload.

| Scenario | 100 entities | 500 entities |
|---|---:|---:|
| Direct cold loader | 663.839 us mean / 680.967 us P95 / 1,231,592 B | 3.883775 ms mean / 4.061329 ms P95 / 5,415,320 B |
| Runtime cold loader | 661.104 us mean / 681.618 us P95 / 1,231,973 B | 3.974731 ms mean / 4.198431 ms P95 / 5,415,449 B |
| Runtime cold loader plus nested completion | 666.139 us mean / 692.924 us P95 / 1,232,136 B | 3.960375 ms mean / 4.106269 ms P95 / 5,416,705 B |
| Warm nested-expansion completion | 221.5 ns / 228.4 ns P95 / 240 B | 228.2 ns / 236.6 ns P95 / 240 B |
| Five repeated synthetic edits | 3.197 us / 3.288 us P95 / 9,960 B | 3.210 us / 3.287 us P95 / 9,960 B |

The 100-entity Runtime loader was 381 bytes larger and 2.735 us faster in mean
time. The 500-entity Runtime loader was 129 bytes larger and 90.956 us slower
in mean time. Both differences are within normal in-process benchmark noise;
no meaningful loader regression or improvement is verified. Warm nested
expansion and repeated editing perform no HTTP requests and show no
entity-count-dependent latency in this fixture.

The benchmark used 8 warm-ups and 30 measured iterations with
BenchmarkDotNet's in-process .NET 11 toolchain. HTTP request counters and
payload byte counts were asserted/reset around each matched path. Independent
process HTTP/LSP measurements remain incomplete for live metadata; the
existing opt-in LSP test starts 15 independent server processes for startup
and first-completion samples, while warm completion remains an in-process
RPC measurement. The independent-process startup/first-completion finding was
reported separately above and was not used to claim an implementation speedup.

### Exact editor-output parity verification

A deterministic parity test now parses one CSDL snapshot through direct
`DataverseODataSchema.ReadAsync` and through
`DataverseMetadataSession.GetODataSchemaAsync`, then serializes completion
fingerprints for nested expansions, navigation properties, bound operations,
unbound operations, parameter completion and alternate-key metadata.
The test compares name, detail, insertion text, symbol, kind, filter text,
snippet text and replacement text.

Choice completion is also checked against direct choice deserialization and
Runtime choice loading. It compares name/detail/insertion/symbol/kind/filter,
snippet and commit-character behavior. Existing dedicated OData tests cover
exact alternate-key and navigation-key completion items.

No editor-output mismatch was observed in the parity test. The migration
does not change CSDL parser or completion code, and the HTTP-loaded schema
produces the same completion fingerprints as the direct parser fixture.

## Tests and behavior parity

The Release CLI suite passed with 1,104 tests, 0 failures and 1 skipped.
Added deterministic Runtime metadata-session coverage verifies:

- CSDL, alternate-key, column-detail and choice requests use `DataverseMetadataSession`
- CSDL and entity-set/operation parsing remains intact
- Choice inference produces picklist/state/status/multiselect metadata correctly
- Narrow column-detail, choice-type and choice-option projections are used
- Repeated choices and table metadata remain scoped to the request session
- Independent sessions do not share metadata
- Environment/profile and principal changes cannot leak metadata
- Cancellation and failed CSDL retrieval recover correctly

The existing OData suite continues to cover completion, nested expansion,
filtering, operation arguments and imports, alternate-key diagnostics,
incomplete documents, hover, choice values and environment cache behavior.
Those tests exercise the unchanged editor models and presentation code after
moving the loader boundary, so migration did not change labels, insertion
text or relationship/choice output.

The opt-in OData LSP probe ran with the warm 100-column completion case and
reported 1,104 passing tests at that point; the 1 skipped corpus test was gated on
an external OASIS corpus file.

## HTTP and payload behavior

The migration preserves request counts for the existing OData cache:

- CSDL is loaded once and refreshed under the existing cache freshness policy
- Alternate keys are loaded once per environment cache entry
- Choice metadata is lazy and requires a type lookup only for an actual choice
  column, then the matching choice endpoint
- Column and date behavior reads remain lazy; repeated columns use the existing
  per-column caches
- Catalog is narrow and uses `EntitySetName`/display fields only where needed

No metadata response payload size increased by design. CSDL and alternate-key
requests remain the same media types and query shapes used before migration.
The Runtime session adds no eager CSDL, catalog or relationship download.

## Verification

- Release CLI suite: 1,104 total, 0 failures, 1 skipped
- Release CLI test project builds successfully
- Benchmark project builds with the in-process .NET 11 workaround
- VSIX staging target completed for `win-x64` and `win-arm64`
- Both staged payloads contain `xrmtools.dll`, `XrmTools.Runtime.dll`,
  `XrmTools.Connections.dll` and the bundled runtime
- Current ARM64 staged CLI passed `--version`, `--help` and closed-stdin
  `backend serve`
- Full VSIX container build was not separately completed in this phase

Known warnings remain: existing MessagePack vulnerability warnings and existing
nullable/xUnit analyzer warnings. No warning was introduced by the migration.

## Known limitations and risks

- The HTTP benchmark is synthetic and does not measure live Dataverse latency.
- The long-lived OData cache still duplicates the Runtime session boundary for
  CSDL and supplemental metadata by design, but it owns environment and
  refresh semantics outside Runtime.
- Runtime CSDL and alternate-key requests do not currently share the same
  request-scoped cache with table or choice reads. Reuse is projection-safe
  and remains inside the existing OData cache lifetime.
- Exact independent-process HTTP LSP measurements were not completed for
  network and large-catalog combinations.
- The full VSIX container is unavailable unless the Visual Studio SDK/MSBuild
  environment is supplied.

## Phase 1F recommendations

Phase 1F should migrate only a remaining consumer if supported by a concrete
payload or request-count benefit. The next work should:

1. Remove any obsolete CLI-only direct metadata helper left after all OData
   consumers are verified.
2. Add independent-process LSP benchmarks for cold/warm CSDL, nested
   expansions and operation completion.
3. Measure long-lived cache hit/miss HTTP counts and payload sizes.
4. Evaluate whether CSDL and Dataverse catalog reads can share a narrow
   environment-scoped session without changing cache lifetime.
5. Preserve OData cache invalidation and environment switching while reducing
   only proven redundant requests.

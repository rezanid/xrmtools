# Phase 1C — SQL language-service metadata migration

## Architecture and migration

Before Phase 1C, the SQL language server owned long-lived
`ODataMetadataCache` instances for table catalogs, table details, choices,
date behavior, and string lengths. Their environment-keyed lifetimes,
freshness, failure recovery, and cancellation behavior already matched the
editor's needs. For SQL, catalog retrieval remained a direct
HTTP/deserialization path through `ExplorerTableMetadataReader` (a helper
also used by FetchXML and OData); table details,
choice options, date behavior, and string lengths already used Runtime
metadata sessions when the LSP cache loaded or refreshed an entry.

The SQL LSP now obtains table suggestions through Runtime's typed table
catalog API. Its details loader requests a SQL-editor projection from the
same Runtime metadata session implementation. This projection retains table
display/type/description/primary-ID metadata, all attributes with type names,
labels and descriptions, and many-to-one/one-to-many join relationships. It
omits Explorer-only keys, many-to-many relationships, and unused attribute
fields. The Explorer reader maps Runtime catalog records to its existing
LSP model; LSP transport, completion formatting, diagnostics, hover, and
presentation remain in the CLI.

The existing LSP caches remain the owners of the longer-lived editor
metadata. A Runtime session is created only when a cache loader runs, not per
keystroke. Thus environment/identity isolation, lazy loading, cache
invalidation, and failure retry semantics are unchanged. No second cache or
cross-request Runtime cache was added. FetchXML and OData consumers continue
using their existing paths and projections.

## Performance

Measurements use the existing synthetic SQL language-service benchmark,
BenchmarkDotNet 0.15.8, .NET 11 in-process toolchain, one launch, 8 warm-ups,
and 15 measured iterations. Baseline measurements were captured before
production changes with the same fixture and settings. Values below are
mean / P95 / allocated per operation; timing results are noisy at these
short durations and should not be read as production-network latency.
BenchmarkDotNet's outlier filtering leaves 14–15 samples in the initial runs
and 27–30 in the supplemental runs.

| Scenario | Before | After |
|---|---:|---:|
| Cold table completion | 6.126 ms / 6.749 ms / 892.27 KB | 5.719 ms / 5.956 ms / 892.20 KB |
| Warm table completion | 4.643 ms / 4.841 ms / 567.08 KB | 4.296 ms / 4.598 ms / 567.41 KB |
| Repeated editing | 1.901 ms / 2.117 ms / 320.83 KB | 1.908 ms / 2.127 ms / 281.44 KB |
| Cold table completion, compact LSP | 3.932 ms / 4.471 ms / 628.04 KB | 4.082 ms / 4.368 ms / 624.29 KB |
| Warm table completion, compact LSP | 1.771 ms / 2.167 ms / 214.87 KB | 2.185 ms / 2.517 ms / 219.22 KB |
| Repeated editing, compact LSP | 1.408 ms / 1.695 ms / 282.81 KB | 1.474 ms / 1.749 ms / 250.30 KB |

The detail fixture is 68,550 bytes with the prior Explorer projection and
42,914 bytes with the SQL-editor projection (25,636 bytes, or 37.4%, smaller).
The table catalog fixture is 59,885 bytes. Timed cold catalog completion
asserts exactly one request; warm completion and repeated editing assert
zero metadata requests. The existing LSP cache therefore continues to avoid
repeat HTTP work.

The initial compact repeated-edit run was slower than baseline, so it was
repeated with 30 measured iterations. The SQL-editor projection measured
1.542 ms mean / 1.532 ms median / 1.835 ms P95 / 283.93 KB; a same-harness
control using the broader Explorer projection measured 1.857 ms mean /
1.899 ms median / 2.096 ms P95 / 281.73 KB. Non-compact repeated editing in
the 30-iteration run measured 1.442 ms mean / 1.407 ms median / 1.616 ms P95 /
241.43 KB. This control indicates the narrower projection does not cause the
initial compact-mode latency increase; that increase is consistent with
in-process timing variability. Compact-mode allocations are essentially
unchanged, while non-compact repeated-edit allocations declined. Cold and
warm timings likewise show no consistent regression. A 30-iteration compact
warm-completion rerun measured 1.913 ms mean / 1.874 ms median / 2.249 ms P95 /
218.70 KB; its 99.9% confidence interval overlaps the baseline interval. The
warm cache-hit code path is unchanged, so the small mean/P95 shift is not
treated as a reproducible regression. No production behavior was changed to
chase benchmark noise.

## Verification and remaining work

The full Release CLI test executable passed: 1,097 tests, 0 failures, and 1
skipped. Added deterministic SQL LSP tests verify that switching environments
does not reuse catalogs or table details across environments, returning to a
warm environment reuses its entries, and canceling a completion wait does
not cancel or poison the shared metadata load. Existing tests exercise SQL
completion, diagnostics, hover, and cache behavior. Runtime tests cover
projection contents, catalog paging, and request counts.

The SQL language-service benchmark project built and ran with synthetic
responses only; no live Dataverse environment was used. The existing
benchmark implementation exercises completion and repeated editing over the
language-server RPC path. A separate packaged-CLI LSP smoke run and full VSIX
container verification were not performed.

Remaining consumers include FetchXML and OData language-service metadata
binding and Explorer operations. Their existing caches and projections were
left unchanged. Phase 1C does not establish a shared long-lived cache
outside the SQL LSP or change metadata invalidation policy.
The FetchXML/OData catalog callers still use the original paged helper; their
metadata migrations remain deferred.

## Next-phase recommendation

Continue with FetchXML metadata binding as a separate migration. First map
its table-catalog, detail, relationship, choice, and date-metadata cache
lifetimes to the Runtime projections, then benchmark its completion path
before and after. Keep presentation and transport adapters in the CLI, and
preserve the existing cache lifetimes unless measurements justify a
deliberate change.

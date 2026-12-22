# Phase 1B.1 — Metadata session performance investigation

## Scope and findings

The request-scoped `DataverseMetadataSession` has four lazily allocated
`ConcurrentDictionary<MetadataKey, Lazy<Task<T>>>` caches for tables, date
behaviors, string lengths, and choices. `Lazy<Task<T>>` ensures concurrent
equivalent misses share one request; failed or canceled tasks are removed so
later calls can retry. Projection and table name form the cache key, and each
session is bound to its selected environment and first resolved identity.
`GetPrincipalAsync` uses a `SemaphoreSlim` only for first principal resolution;
subsequent sends use the already-resolved principal.

SQL planning independently groups table requirements, unions required
attributes, and starts one table read per required projection. This avoids
duplicate table reads for aliases and self-joins before the session cache is
consulted. The session cache remains useful for equivalent requests from
separate planning stages and concurrent callers. Replacing either mechanism
with a plain dictionary would weaken concurrency safety or merely move
deduplication responsibilities.

The initial allocation increase for joined planning is small at whole-query
scale: the matched joined SQL scenarios allocate roughly 50 KB, while a
completed metadata cache hit itself allocated 200 B. The cache-hit benchmark
isolates a measurable per-call cost, though it does not explain the entire
joined-query allocation delta. The principal semaphore is allocated once per
session (part of the measured 184 B construction); no evidence justified
replacing its simple first-resolution gate.

## Change

`GetOrLoadAsync` now checks the cache before constructing a candidate `Lazy`,
returns an already-completed successful task directly, and only enters an
async failure-cleanup path for incomplete or unsuccessful tasks. Failed and
canceled results still remove the exact cache entry, preserving retry and
concurrent replacement behavior. No cache lifetime, identity, projection, SQL
planning, or HTTP behavior changed.

This is deliberately limited to the cache-hit path. The alternatives of
replacing the concurrent caches, removing planner-level deduplication, or
replacing the principal semaphore were not adopted: each adds concurrency or
failure-recovery complexity without evidence of a compensating benefit.

## Measurements

Release BenchmarkDotNet 0.15.8, in-process .NET 11 toolchain, 8 warm-ups and
15 measured iterations, synthetic Dataverse responses; no live environment.
The normal process toolchain did not recognize the installed .NET 11 runtime.
The matched benchmark does not include a median column; P95 and standard
deviation are reported where available. Latency is environment-sensitive, so
the first-page scenarios were repeated. `dotnet-trace`/`dotnet-counters` were
not installed; allocation diagnosis used isolated `MemoryDiagnoser`
benchmarks, not sampling profiles.

### Metadata session microbenchmarks

| Operation | Before mean / P95 / allocated | After mean / P95 / allocated | Requests |
|---|---:|---:|---:|
| Construct session | 16.12 ns / 16.16 ns / 184 B | 16.20 ns / 16.26 ns / 184 B | 0 |
| Completed cache hit | 54.74 ns / 54.88 ns / 200 B | 41.39 ns / 41.49 ns / 96 B | 0 |
| One cold table lookup | 2.856 us / 2.872 us / 8,280 B | 2.893 us / 2.914 us / 8,120 B | 1 |
| Two distinct projections | 6.170 us / 6.947 us / 16,256 B | 5.746 us / 5.775 us / 15,936 B | 2 |
| Eight concurrent equivalent misses | 17.387 us / 19.943 us / 14,656 B | 15.634 us / 16.657 us / 14,281 B | 1 |

The completed-hit fast path reduces its isolated allocation by 52% and mean
latency by 24%. Cold and distinct-projection allocations improve slightly.
Concurrent-miss latency varied substantially between candidate runs (20.975
us in the first focused run and 15.634 us in the final focused run), while
allocation fell about 2.5% and the request count remained one. The concurrent
microbenchmark has scheduling sensitivity; it does not support a claim of a
reproducible latency improvement or regression.

### SQL planning and first-page retrieval

Matched `SqlPlanningBenchmarks` scenarios use synthetic metadata, an in-memory
backend, and 8 warm-ups/15 measured iterations. `PlanningThroughFirstPageAsync`
includes the synthetic first-page retrieval; metadata is primed during setup.
The table gives mean / P95 / allocated. The second post-change run repeats
first-page retrieval only.

| Scenario | Before | After run 1 | After repeat |
|---|---:|---:|---:|
| Simple | 324.8 us / 330.4 us / 58.94 KB | 340.6 us / 359.0 us / 59.08 KB | 337.2 us / 364.9 us / 59.09 KB |
| Parameterized join | 391.4 us / 395.5 us / 104.26 KB | 400.1 us / 422.9 us / 104.22 KB | 386.1 us / 393.9 us / 104.06 KB |
| Repeated join | 384.9 us / 390.1 us / 108.67 KB | 407.2 us / 428.7 us / 108.46 KB | 399.0 us / 412.0 us / 108.33 KB |
| Self-join | 359.0 us / 374.4 us / 89.86 KB | 396.6 us / 424.1 us / 89.78 KB | 379.2 us / 401.1 us / 89.71 KB |

Warm planning allocations also declined slightly: simple CLI 26.69 to 26.49
KB, parameterized-join CLI 50.17 to 49.90 KB, and repeated-join CLI 49.21 to
48.92 KB. The first-page latency shifts are inconsistent between runs and
overlap the observed run-to-run variation; they are not treated as a
reproducible regression. Allocation improvements at query scale are small,
as expected from the isolated cache-hit result.

The synthetic request counts and metadata response sizes did not change.
Representative first-plan counts were: simple query 1 request / 146 bytes;
parameterized or repeated join 2 / 927 bytes; self-join 1 / 683 bytes; date
behavior 2 / 303 bytes; and string length 2 / 196 bytes. The focused cache
benchmarks continued to produce exactly one request for a cold lookup, two
for different projections, and one for eight concurrent equivalent misses.
The optimized code does not add metadata requests or payload bytes.

## Verification and follow-up

The complete Release CLI test suite passed: 1,093 tests, 0 failures, 0 errors,
1 skipped. Existing deterministic tests cover concurrent deduplication,
projection isolation, independent-operation isolation, environment and
identity binding, failure retry, and cancellation recovery. The focused
benchmark additionally asserts request counts for cold, distinct-projection,
and concurrent cases. No additional consumer was migrated.

Known limitation: these synthetic warm-planning benchmarks isolate CPU and
allocation behavior but do not model Dataverse network latency or a cold
process's full startup cost. The small allocation reductions should be
re-evaluated in realistic end-to-end traces if they become material. For the
next roadmap phase, retain the explicit operation lifetime and measure each
new consumer's actual projection/request pattern before considering broader
cache or principal-resolution changes.

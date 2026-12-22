# Phase 1D — FetchXML language-service metadata migration

## Architecture and migration

FetchXML language-service table catalogs and table details previously used
`ExplorerTableMetadataReader`'s direct Dataverse HTTP/deserialization path.
That path returned the broader Explorer metadata shape, including fields
FetchXML binding did not use. FetchXML already used Runtime-backed loaders
for choice options and date behavior.

FetchXML composition now routes catalog and table-detail reads through the
Runtime metadata session. `DataverseTableProjection.FetchXml()` requests the
table display/type/description/primary-ID fields, attribute logical names,
types, labels and descriptions, and the relationship data needed for link
resolution, including many-to-many intersect metadata. It omits Explorer-only
keys and unused relationship navigation fields. The projection has its own
cache key so a narrower FetchXML response cannot be mistaken for a complete
Explorer or SQL definition.

`ExplorerTableMetadataReader` remains the CLI adapter that maps Runtime
records into the existing FetchXML editor model. LSP binding, completion,
diagnostics, hover and presentation remain outside Runtime. The existing
FetchXML language-server caches continue to own their per-environment
catalog, table-detail, choice and date entries. Runtime sessions are created
when those loaders run, not per keystroke; no new cache layer or changed
invalidation policy was introduced. OData and unrelated Explorer consumers
remain on their existing paths.

## Performance

The paired Release benchmarks use BenchmarkDotNet 0.15.8, the in-process
.NET 11 toolchain, synthetic HTTP metadata and the same LSP harness for both
paths. Each run used 8 warm-ups and 30 measured iterations. No live Dataverse
environment was used. The first-run values below are retained as historical
data, but the follow-up investigation later in this report shows that their
timings and cold-catalog allocation split are order-sensitive and must not be
used to claim comparative improvements.

| Scenario | Explorer path | FetchXML Runtime path |
|---|---:|---:|
| Cold catalog completion | 864 us / 972 us / 58.51 KB | 349 us / 422 us / 186.16 KB |
| Warm catalog completion | 548 us / 684 us / 24.47 KB | 153 us / 203 us / 21.27 KB |
| Cold nested-link completion | 3.927 ms / 4.462 ms / 549.30 KB | 631 us / 753 us / 551.55 KB |
| Five repeated nested-link edits | 9.174 ms / 10.202 ms / 1,561.34 KB | 1.669 ms / 1.815 ms / 1,553.79 KB |
| Cold relationship resolution | 2.135 ms / 2.329 ms / 325.68 KB | 493 us / 594 us / 261.39 KB |
| Warm relationship resolution | 284 us / 379 us / 18.16 KB | 127 us / 198 us / 17.14 KB |
| Cold choice completion | 655 us / 779 us / 83.07 KB | 237 us / 325 us / 75.75 KB |
| Warm choice completion | 248 us / 329 us / 21.45 KB | 180 us / 283 us / 19.43 KB |

The synthetic catalog is 354 bytes in either path. For 96-attribute table
fixtures, detail payloads decreased from 42,781 to 27,759 bytes for Account,
42,281 to 27,226 bytes for Contact, and 40,394 to 25,723 bytes for Tag.
Resolving a two-table relationship decreased the combined payload from
83,175 to 53,482 bytes. Choice payload size remained 5,316 bytes.

Request counts were asserted in the benchmark harness and did not increase:
cold/warm catalog completion made 1/0 requests in both paths; cold nested
link details made 1 table request and five subsequent edits made 0 additional
metadata requests; cold/warm relationship resolution made 2/0 table requests;
and cold/warm choice completion made 1/0 choice requests. The catalog and
detail migration therefore reduces payload without claiming a request-count
reduction over the existing cache behavior.

Isolated catalog-reader measurements remain close: Explorer used 4.66–4.67 KB
at 2.2–2.4 us, and Runtime used about 5.2 KB at 2.5–2.7 us. The roughly
0.53 KB reader-level difference is small and consistent with the Runtime
adapter's additional projection mapping; it cannot explain the original
120+ KB LSP allocation split.

## Benchmark anomaly investigation

The original cold-catalog allocation split is a BenchmarkDotNet measurement
artifact, not a production allocation regression. Reversing the `Params`
declaration did not reverse execution: BenchmarkDotNet sorted the cases by
parameter value. A controlled reverse-order run used temporary parameter
labels to force FetchXML Runtime to execute first. The same 8-warm-up,
30-measurement in-process job then showed that the second implementation was
much faster regardless of which implementation it was, while the large
allocation reading also moved to whichever implementation ran second:

| Scenario | Explorer first: Explorer; Runtime | Runtime first: Runtime; Explorer |
|---|---:|---:|
| Cold catalog | 5.224 ms / 10.063 ms / 57.20 KB; 267 us / 346 us / 182.47 KB | 5.978 ms / 13.119 ms / 64.12 KB; 924 us / 1.395 ms / 182.35 KB |
| Warm catalog | 2.516 ms / 3.791 ms / 21.63 KB; 133 us / 174 us / 21.47 KB | 1.910 ms / 3.239 ms / 26.17 KB; 699 us / 1.164 ms / 21.32 KB |
| Five repeated edits | 32.990 ms / 42.090 ms / 1,496.66 KB; 2.115 ms / 2.418 ms / 1,530.96 KB | 29.616 ms / 35.312 ms / 1,489.81 KB; 8.421 ms / 11.760 ms / 1,548.55 KB |

Each cell reports mean / P95 / BenchmarkDotNet allocated bytes. This order
reversal explains the earlier apparent FetchXML timing advantage and the
cold allocation increase: both effects follow execution position, not the
metadata implementation. The LSP completion request awaits work performed by
the RPC server and its asynchronous continuations; the in-process
MemoryDiagnoser result is therefore not a reliable process-wide allocation
measurement for this workload. The benchmark also reports minimum iteration
times far below its 100 ms recommendation and multimodal distributions, so
the reported latency means and tails are too noisy to support an optimization
claim.

To check the allocation finding independently, a temporary Release probe ran
the cold-catalog operation in separate processes, with 8 warm-ups and 25
measured operations per process, and sampled
`GC.GetTotalAllocatedBytes(precise: true)` around each completed request. With
default tiered compilation, the process-wide median was 142,712 bytes for
Runtime and 142,664 bytes for Explorer. With `DOTNET_TieredCompilation=0`,
both medians were 142,136 bytes. This confirms that the implementation-level
allocation difference is negligible for this scenario; it does not support
the original 58.51-versus-186.16 KB claim.
The process-wide counter establishes that the discrepancy is in measurement
accounting, but does not attribute allocations to individual call sites. A
managed allocation stack trace was not captured: `dotnet-trace`,
`dotnet-gcdump` and PerfView were unavailable, and the available Windows
Performance Recorder profile could not be decoded without WPA.

The isolated latency probe also did not establish a stable speed winner.
With tiered compilation enabled, median / P95 was 4.285 / 10.211 ms for
Runtime and 10.967 / 26.680 ms for Explorer. With tiering disabled, it was
1.906 / 3.686 ms and 1.434 / 4.141 ms, respectively. These 25-operation
process samples have broad tails and the relative result changes with the
tiering setting; treat them as diagnostics, not matched performance claims.
The cache state and HTTP counts were validated on every measured operation:
each cold catalog operation used a new environment identity and made exactly
one 354-byte catalog request. No extra request or cross-environment cache
reuse was observed.

The exact editor-output parity test
`FetchXmlProjectionPreservesEditorCompletionContents` compares serialized
completion and hover results produced through the Explorer and Runtime
projections, including labels, insertion text and completion metadata,
relationship suggestions, and status/multiselect choice values. It passed
with the full Release CLI test suite. Thus content parity and the narrower
payload sizes are verified; comparative latency remains inconclusive. The
temporary reversed-order labels were reverted, and no production
optimization was justified by these measurements.

## Verification and remaining work

The Release CLI suite passed with 1,100 tests, 0 failures and 1 skipped.
Focused tests cover the FetchXML projection fields, relationship data,
projection-cache isolation, and use of the Runtime catalog by FetchXML.
The benchmark project compiled and its scenarios passed their HTTP request
count and response-size assertions.

The `IncludeXrmToolsCliInVsix` staging target completed for both `win-x64`
and `win-arm64`. Each staged payload contains `xrmtools.dll`,
`XrmTools.Runtime.dll`, `XrmTools.Connections.dll`, the .NET host and
`Microsoft.NETCore.App` 11.0.0 runtime files. On the current ARM64 machine,
the staged CLI passed `--version`, `--help`, and `backend serve` with stdin
closed. A full VSIX container was not produced: Visual Studio MSBuild could
not resolve `Microsoft.NET.Sdk`; the .NET SDK MSBuild attempt did not resolve
the Visual Studio SDK/package references required by the VSIX project.

Remaining work includes the OData language-service migration and other
non-FetchXML consumers of the broad Explorer reader. Comparative completion
latency and allocation call-site profiling remain unverified; the full VSIX
container build is also unavailable. For the next roadmap step, migrate OData
as a separate consumer: define its actual projection needs, preserve its
existing LSP cache lifetime, and use an out-of-process async benchmark or
process-wide allocation instrumentation for matched measurements.

# Phase 1A — shared SQL planning runtime

Phase 1A extracts SQL planning behind a typed Runtime boundary used by both the CLI and the private backend. Public CLI syntax and the private protocol remain unchanged.

## Baseline and environment

Measurements were taken on `feature/cli-v3` at `8314a4269bb245077f9fd152c26c8708e85bfd4f` before production edits. The Phase 0 work was committed at that revision; the working tree was clean and up to date with `origin/feature/cli-v3`. All Phase 1A changes remain uncommitted.

Environment: Windows 11 build `10.0.26300`, .NET SDK `11.0.101`, runtime `.NET 11.0.1`, ARM64. BenchmarkDotNet identified the processor as “Apple Silicon 3.20GHz, 4 CPU”; this is its literal environment report.

The CLI Release suite ran before and after the extraction:

| Run | Total | Failed | Errors | Skipped |
|---|---:|---:|---:|---:|
| Before | 1,080 | 0 | 0 | 1 |
| After | 1,086 | 0 | 0 | 1 |

The skipped test requires the external OASIS corpus file. Benchmarks used synthetic metadata and fake HTTP only; no live Dataverse environment was accessed.

## Measurements

Startup was measured by launching the Release `xrmtools.exe --help` directly, with 3 warm-ups and 25 measured fresh processes. Percentiles use nearest rank.

| Measurement | Before | After | Change |
|---|---:|---:|---:|
| Startup median | 50.023 ms | 47.747 ms | -4.5% |
| Startup p95 | 52.465 ms | 49.591 ms | -5.5% |

The adapter benchmark covers CLI `sql explain`, backend `sql.plan`, and backend planning through the first page. Each scenario uses a simple parameterized query or a parameterized join. The before/after comparison uses the same inputs and BenchmarkDotNet `ShortRun` settings (3 warm-ups, 3 measured iterations, in-process toolchain, MemoryDiagnoser, p95). Values below are mean / p95 / allocated KB per operation.

| Path | Before | After | Mean change |
|---|---:|---:|---:|
| CLI planning — simple | 239.6 µs / 264.6 µs / 32.50 KB | 223.6 µs / 232.7 µs / 32.48 KB | -6.7% |
| Backend planning — simple | 139.0 µs / 155.2 µs / 30.80 KB | 131.5 µs / 134.4 µs / 30.78 KB | -5.4% |
| Planning through first page — simple | 353.8 µs / 360.5 µs / 67.23 KB | 377.4 µs / 391.9 µs / 67.12 KB | +6.7% |
| CLI planning — join | 252.6 µs / 262.5 µs / 47.63 KB | 238.2 µs / 242.0 µs / 47.62 KB | -5.7% |
| Backend planning — join | 155.0 µs / 161.9 µs / 47.67 KB | 144.2 µs / 144.4 µs / 47.71 KB | -7.0% |
| Planning through first page — join | 386.7 µs / 395.8 µs / 101.85 KB | 398.8 µs / 403.2 µs / 101.89 KB | +3.1% |

The initial matched run suggested slower first-page planning, so I ran a post-extraction higher-sample follow-up (8 warm-ups, 15 measured iterations). It measured 344.8 µs mean / 370.1 µs p95 / 67.11 KB for the simple query, and 396.3 µs / 428.3 µs / 101.87 KB for the join. This is a noise check, not a matched high-sample comparison: the original baseline had only 3 measured iterations. The apparent simple-query slowdown did not repeat; the joined mean remained about 2.5% above the short-run baseline, with a noisy tail and no defensible conclusion of a material regression.

Warm-plan metadata requests were unchanged before and after: one request per simple query and two per join, for both CLI and backend. Allocations were effectively flat (largest difference in the matched run: +0.04 KB). No duplicate metadata loads were observed.

Commands:

```powershell
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release
dotnet run --project src\XrmTools.Cli\Benchmarks\XrmTools.Cli.Benchmarks.csproj -c Release -- --filter *SqlPlanningBenchmarks* --job short --inProcess
dotnet run --project src\XrmTools.Cli\Benchmarks\XrmTools.Cli.Benchmarks.csproj -c Release -- --filter *SqlPlanningBenchmarks* --iterationCount 15 --warmupCount 8 --launchCount 1 --inProcess
dotnet msbuild src\XrmTools\XrmTools.csproj -target:IncludeXrmToolsCliInVsix -property:CreateVsixContainer=true -property:Configuration=Release -verbosity:minimal
```

The first benchmark command ran against the original implementation before production edits and again after extraction. BenchmarkDotNet's normal process toolchain did not recognize .NET 11, so the in-process toolchain was used for both matched runs.

## Implementation and verification

`XrmTools.Runtime` now owns SQL planning and shared date semantics. CLI and backend adapters parse and validate once, then use the same staged planning APIs; host-side wire records, projection, console formatting, FetchXML execution and backend-specific choice-label handling remain in the CLI assembly. The VSIX publish target succeeded for `win-x64` and `win-arm64`, and both staged payloads contain `xrmtools.dll`, `XrmTools.Runtime.dll`, Connections and the bundled .NET runtime. The packaged ARM64 CLI `--help` and `backend serve` `hello` protocol smoke tests passed using an isolated `XRMTOOLS_HOME`.

Offline parity tests compare CLI/backend plans, projected columns, diagnostics and FetchXML translation; they also cover invalid syntax and qualifiers before remote work, missing parameters, offline validation and cancellation. The existing Release suite continues to cover HAVING, code generation, choice labels and projection behavior.

The full VSIX container was not built or inspected; verification covered the actual CLI payload staging target and its inclusion rule. Publish output emitted existing MessagePack `NU1902`/`NU1903` package advisories and compiler/analyzer warnings; dependencies were not changed as part of this phase.

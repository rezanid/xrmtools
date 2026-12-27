# Phase 2B.1: CLI parsing and discovery

## Design

`CliComposition` registers concrete resource/action definitions. Public
actions declare ordered positional arguments, shared options, descriptions
and available output shapes. `CliParser` binds to canonical long names
regardless of which spelling was used, keeps repeatable values in order,
and validates arity, duplicates, enumerated values, shapes and mutually
exclusive query sources before dispatch. It accepts `--option=value` and
`--` for literal positionals. Qualified identifiers can be declared without
interpreting ordinary profile names or file paths as identifiers. Parser
errors point to the relevant command help; execution and private protocol
errors retain their existing behavior.

The same definitions emit grouped human help, a machine-readable catalogue
at root/resource/action scope, and per-action `--schema`. Discovery runs
before dispatch, using no profile data, credentials or network. The schema
response contains two independent JSON Schema 2020-12 documents:

- `input` describes normalized named arguments and long options without
  the `--` prefix. A present flag is `true`, a repeated option is an array,
  and query-source exclusivity is a `oneOf`. This is descriptive, not a
  supported JSON invocation route. File contents, Dataverse-dependent
  validation and cross-field rules still owned by handlers are not implied.
- `output` describes successful results. `$defs` is keyed by format; the
  outer schema accepts any of those formats. Query row properties depend
  on the projection. CSV, Markdown and XML describe text documents.
  No current action advertises a metadata envelope; that requires the
  deferred formatter and operation-specific metadata.

The public catalogue lists working actions only. `backend serve` and the
three language-server entry points remain directly callable by the VSIX,
but are excluded from the public catalogue. No backend JSON or LSP framing
changed. Public migration uses `env`, `--env`/`-e`, `--format`/`-f`,
`--output`/`-o` for the existing FetchXML file destination, `sql run`, and
two positional names for `env rename`. SQL and FetchXML accept a file,
`-` for stdin, or `--query`/`-q`, without changing the query engines.

## Parser decision

Evolve the existing parser. It had a small deployment footprint and kept
service construction lazy, but its one-positional model and hand-built
help could not represent the full contract. The replacement stays in the
CLI assembly and keeps framework-specific parsing types out of Runtime.
It introduces no package and uses direct scans for the small command and
option sets. Known regular expressions are source-generated; the catalogue
writer uses `Utf8JsonWriter` rather than reflecting over handler types.

System.CommandLine provides mature tokenization, aliases, arity, built-in
help and a richer tree. It would reduce the amount of token parsing owned
here if the grammar grew substantially. Xrm Tools would still need a
metadata layer for grouped help, output schemas, private-command
visibility and command constraints. The SDK's System.CommandLine
3.0.1.0 assembly used for the evaluation was 399,184 bytes and is not a
runtime dependency of this executable. The trial used a resource, action,
file argument, environment option and repeatable parameter, and verified
the same parsed values. It did not implement Xrm Tools discovery or all
validations; numbers do not establish startup or help costs for that
alternative.

## Release performance

Baseline `52d49c8` was built and measured before production changes. Both
builds ran on Windows ARM64 with SDK 11.0.101 and runtime 11.0.1.
The in-process probe uses one fresh worker per case, 20,000 warm-up calls
and nine samples of 20,000 calls with tiered compilation disabled. It
measures elapsed time and current-thread managed allocation around the
synchronous workload. The binding workload uses
`query.xsql --env dev --param a=1 --param b=2`, excluding services, command
construction and reflective setup. System.CommandLine additionally resolves
the `sql validate` route and reads bound values, so this comparison is
indicative, not a claim about isolated framework tokenization.

| Warm workload | Baseline | Phase 2B.1 | System.CommandLine |
| --- | ---: | ---: | ---: |
| Bind file, environment and two parameters | 235 ns / 848 B | 388 ns / 616 B | 3,409 ns / 6,872 B |
| Root human help | 0.554 us / 1,992 B | 0.723 us / 3,200 B | Not measured |
| SQL validate human help | 0.345 us / 912 B | 0.694 us / 5,240 B | Not measured |
| Root JSON help | Unsupported | 78.557 us / 95,136 B | Not measured |
| SQL validate JSON help | Unsupported | 5.833 us / 5,632 B | Not measured |
| SQL validate input/output schema | Unsupported | 3.082 us / 3,928 B | Not measured |

Binding is slower than the minimal baseline while allocating 27% less;
the new workload includes validation of parameter shape and source
exclusivity. Discovery does more work and emits more content than baseline
help. Neither JSON help nor schema discovery was implemented in the
baseline; rejection latency would not be an equivalent comparison.

Cold measurements include apphost start, JIT, redirected stdout/stderr
and process exit. Every sample is a fresh process, three launches are
discarded per case, and two runs of 25 samples each are reported for each
build. Build order was final/baseline/baseline/final with default tiering.
These are ranges of per-run medians and p95s, not pooled percentiles.

| Cold invocation | Baseline p50 / p95 | Phase 2B.1 p50 / p95 |
| --- | ---: | ---: |
| `--version` | 50.3-51.1 / 52.2-69.7 ms | 52.6-53.9 / 56.6-57.9 ms |
| `--help` | 53.2-56.6 / 54.7-78.2 ms | 54.7-54.9 / 56.2-57.3 ms |
| `sql validate --help` | 53.5-53.6 / 55.5-57.3 ms | 54.6-55.0 / 56.4-56.7 ms |
| `--help -f json` | Unsupported | 56.3-57.2 / 83.1-87.8 ms |
| `sql validate --schema` | Unsupported | 56.5-60.0 / 57.5-78.4 ms |

Version and leaf-help medians increased modestly on this machine. Root
human-help medians were within the two baseline medians. The spread in
repeated runs, especially at p95, does not justify a precise startup
regression threshold. The baseline was also measured before editing with
tiering disabled; those runs are not mixed into the cold table.

## Verification

The full Release CLI suite passed 1,209 tests, with one optional published
OData ABNF corpus test skipped and no failures. The suite includes real
apphost discovery with an unusable data directory, equivalent stdin and
inline SQL validation, backend `hello`, all three LSP stdio launches, and
the SQL/FetchXML execution regressions. Definition tests compare argument
and option constraints across help and schemas and verify usage errors do
not dispatch.

`dotnet pack` produced a tool package containing the CLI, Runtime and
Connections assemblies. Installation from the local package feed and
`Test-Payload.ps1` passed. The actual `IncludeXrmToolsCliInVsix` target
staged both `win-x64` and `win-arm64`, and each bundled runtime passed that
smoke script, including JSON help and schema. The full VSIX container build
still fails at the previously documented `EnvDTE`/`Microsoft.VisualStudio.Interop`
duplicate types in `XrmTools.WebResourceProjectTemplate` (CS0433). Existing
MessagePack package advisories were reported; no dependencies changed.

The Release builds, temporary benchmark probe and raw results are under
the ignored `src\XrmTools.Cli\out\phase2b-*` paths. The full suite is
reproducible from `src\XrmTools.Cli` with:

```powershell
dotnet run --project .\Tests\XrmTools.Cli.Tests.csproj -c Release
```

## Deferred behavior and boundaries

The phase boundary leaves one explicit contract conflict: retaining
app-profile creation and draft testing without changing the existing
credential model leaves `--credentials <prefix>` as the sole spelling for
that workflow. It is not an alias for new options. Replacing it with
reference-based individual credential options belongs with profile
management, not a parser shim. Profile resolution still uses a saved
profile name or current selection; repository binding, URL targeting,
interaction safeguards and profile management semantics are not redesigned.

Command-specific rendering and execution exit codes remain in place.
There is no `doctor` placeholder, public metadata or OData execution
command, new paging or parameter typing, general output/envelopes, or
structured execution-error contract. SQL run remains JSON-only on stdout;
FetchXML retains its existing formats and file export. No live Dataverse
or installed VSIX validation was performed.

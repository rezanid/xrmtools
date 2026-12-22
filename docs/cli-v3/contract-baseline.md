# CLI contract baseline

Observed on `feature/cli-v3` at `61dab21`, before the Phase 0 refactor. This records the current implementation; the proposed syntax is kept separate below. Sources: `src/XrmTools.Cli/Cli/CliComposition.cs`, `CliApplication.cs`, `EnvironmentCommands.cs`, `Sql/SqlCommands.cs`, `FetchXml/FetchXmlRunCommand.cs`, `BackendServer.cs`, `src/XrmTools.Cli/Cli/XrmTools.Cli.csproj`, and the VSIX caller files named in the protocol section.

## Public commands and options (observed)

The root help is `xrmtools <area> <action>`, with areas in composition order: `env|environment`, `odata`, `fetchxml`, `sql`, `backend`. Root `--help`/`-h` and `--version` are supported; help is also accepted as the only argument after an area or action. Command and option names are case-sensitive. Positionals precede or may be interleaved with options; the parser accepts one positional argument only. Option values beginning with `-` are rejected. Non-repeatable options may be supplied once; required options must be present. The command descriptor array controls help order.

| Command | Required positional | Options: required; optional (`*` = repeatable) | Current default/behavior |
|---|---|---|---|
| `env add` | `name` | `--url <url>`; `--auth <federated\|certificate\|client-secret>`, `--credentials <prefix>`, `--no-login` | User profiles sign in and become current after success; `--no-login` skips both. App profiles do not sign in. |
| `env test` | `name` | `--url <url>`; `--auth <federated\|certificate\|client-secret>`, `--credentials <prefix>` | Tests an unsaved profile. |
| `env rename` | `name` | `--to <name>` | Renames a saved profile. |
| `env use` / `env remove` | `name` | — | Selects / removes a saved profile. |
| `env list` | — | — | Lists profiles and marks the current one. |
| `env login` | — | `--environment <name>`, `--method <browser\|device-code\|wam>` | Current environment; automatic sign-in method. |
| `env logout` | — | `--environment <name>` | Current environment. User-auth profiles only. |
| `env whoami` | — | `--environment <name>`, `--output <text\|json>` | Current environment; text output. |
| `sql validate` | `file` | —; `--env <name>`, `--param <name=value>*` | Current environment when metadata/parameters require it; without one and without parameters, reports syntax validity without metadata. |
| `sql explain` | `file` | —; `--env <name>`, `--output json`, `--param <name=value>*` | Current environment; JSON plan. |
| `sql translate` | `file` | —; `--env <name>`, `--to fetchxml`, `--param <name=value>*` | Current environment; prints planned FetchXML. |
| `sql execute` | `file` | —; `--env <name>`, `--param <name=value>*` | Current environment; streams JSON rows. |
| `sql lsp` | — | `--stdio` | Runs the SQL language server on standard I/O. |
| `fetchxml run` | `file` | —; `--environment <name>`, `--param <name=value>*`, `--params-file <file.json>`, `--output <json\|csv\|markdown>`, `--output-file <path>`, `--expect-rows <count>` | Current environment; JSON to stdout. An output file suppresses row output on stdout. |
| `fetchxml lsp` | — | `--stdio` | Runs the FetchXML language server on standard I/O. |
| `odata lsp` | — | `--stdio` | Runs the OData language server on standard I/O. |
| `backend serve` | — | — | Starts the private line-oriented backend protocol on standard I/O. |

`--param` is optional and repeatable in both SQL and FetchXML. SQL rejects duplicate parameter names case-insensitively while reading the options. FetchXML applies a flat JSON parameter file first, then scalar `--param` overrides; repeated override names are rejected case-sensitively, unknown names are rejected, and XML fragment parameters must come from the file. The two commands also intentionally have different environment option spellings: SQL uses `--env`; FetchXML uses `--environment`.

## Streams, help and errors (observed)

Help and version write to stdout and do not resolve profiles or initialize credentials. Normal command results use stdout; diagnostics and interactive sign-in instructions use stderr. SQL and FetchXML results may stream to stdout or, for FetchXML, to `--output-file`. The language servers use stdio for their protocol. `backend serve` writes protocol JSON lines to stdout and does not print CLI help there.

`CliApplication.RunAsync` returns 0 on success; 2 for `ConnectionConfigurationException`; 1 for `ConnectionException`; 3 for FetchXML row-count mismatch; and 130 for cancellation/sign-in cancellation. Local I/O, permission and argument exceptions return 2 with a generic local-data/output diagnostic. Unknown root commands and invalid arguments are configuration errors and write to stderr. Other exception types are not normalized by the top-level catches.

## Private backend protocol and VSIX consumers (observed)

`backend serve` reads one JSON request per input line. Requests require a non-empty GUID `id`; a line over 1 MiB or invalid JSON is rejected. Up to 32 operations may be active; IDs cannot be reused while active. A `cancel` request uses the target operation's ID and produces no separate completion event. Results/events are JSON lines on stdout (`complete`, `error`, `instruction`, `upload`, `headers`); upload and download bodies use current-user named pipes. Errors include stable codes such as `configuration`, `connection`, `signInRequired`, `cancelled`, `timeout`, `transport` and `internal`. The VSIX `CliBackendClient` starts one bundled `backend serve` process, writes requests, routes events and sends cancellation.

| Private operation(s) | Current production consumer / role |
|---|---|
| `profiles.list`, `profiles.importVsix`, `profiles.use`, `profiles.save`, `profiles.test`, `auth.signOut` | `XrmTools/Environments/CliEnvironmentProfiles.cs`: profile catalog, migration from VSIX settings, editing and authentication actions. |
| `auth.identity`, `auth.signIn` | `XrmTools/Environments/CliDataverseConnection.cs`: cached principal lookup and interactive sign-in retry. |
| `http.send`, `sql.page`, `explorer.tableChildren`, `explorer.tables`, `explorer.solutions` | `XrmTools/WebApi/CliWebApiTransport.cs`, used by `CliDataverseConnection` and `DataverseExplorer/Services/ExplorerTableMetadataClient.cs`. Relays scoped Dataverse HTTP, SQL pages and Explorer metadata. |
| `sql.template` | `XrmTools/DataverseExplorer/Services/TableSqlCommandProvider.cs`: creates a starter SQL document from a selected table. |
| `sql.plan` | `XrmTools/Sql/SqlEditor.cs`: plans SQL for editor actions and code/FetchXML generation. |
| `hello`, `profiles.resolveUrl`, `profiles.rename`, `profiles.import`, `explorer.tableMetadata` | Implemented by the private backend. No direct production VSIX call was found in the current source search; protocol tests and/or benchmark clients exercise some of these operations. |

Source ownership is currently shared rather than extracted: `XrmTools.Cli/Cli/XrmTools.Cli.csproj` references the separate Connections project, but links SQL and Explorer metadata sources from `XrmTools.Core`, and FetchXML/OData parsing, execution and export sources from the VSIX project. The project comment explicitly avoids referencing the .NET Framework VSIX assembly. The CLI test project references the CLI and additionally links two FetchXML source files. Treat linked files as shared source, not a migrated service boundary.

## Phase 0 evidence

Before changes, `dotnet run --project src/XrmTools.Cli/Tests/XrmTools.Cli.Tests.csproj -c Release` completed with 1,076 tests, 0 failures, 0 errors and 1 skipped (the external OASIS corpus test). Existing compiler/analyzer and package advisory warnings were present. The release apphost was measured directly, excluding compilation: 3 warm-ups and 25 fresh `xrmtools.exe --help` launches; median **48.052 ms** on this machine.

## Proposed direction and open syntax decisions (not current behavior)

The roadmap's candidate examples use `fetchxml execute`, `-e`/`--env`, and a broader command tree such as `metadata table get`, `trace list`, and `mcp serve`. None is implemented by this baseline. Resolve at least these choices before changing the public CLI:

Public syntax may break. Do not retain aliases solely for backward compatibility.

1. **Environment switch:** choose one spelling across commands and decide whether a short form is useful.
2. **FetchXML verb:** choose a common query verb such as `run` or `execute`.
3. **Parameter precedence/casing:** preserve the current params-file-then-CLI override order and each parser's name comparison; or standardize precedence and case rules for SQL and FetchXML, documenting any breaking change.
4. **Output contract:** keep current command-specific plain output/streaming and FetchXML's JSON default; or define a common result envelope and explicit output formats across query commands.

Suggested first shared operation for Phase 1: centralize SQL planning behind one typed operation used by `SqlCommands` and `BackendServer`'s `sql.plan`. Both currently repeat parsing, qualifier validation, metadata loading and preparation before calling `SqlQueryService`; existing CLI integration and backend tests can compare the same plan fixtures without live Dataverse or public syntax changes.

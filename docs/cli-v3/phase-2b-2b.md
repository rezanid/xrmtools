# Phase 2B.2B — Live Dataverse integration testing foundation

Status: complete (uncommitted, awaiting review).

## Goal

Add a dedicated, explicitly opt-in live test suite that exercises the CLI and Runtime against a real Dataverse sandbox. It must be strictly read-only and fail closed on any doubt about the target environment. The existing offline suite stays deterministic and needs no credentials.

| Setting | Value |
| --- | --- |
| Environment | `sand-us-01` |
| Organization URL | `https://sand-us-dyn-01.crm.dynamics.com/` |
| Organization ID | `7a436fda-394e-f111-b31d-000d3a5cc332` |
| Solution / publisher prefix | `XrmToolsIntegration` / `xrmt` |
| Credentials | Windows user variables `XRMTOOLS_TEST_CLIENT_ID`, `XRMTOOLS_TEST_TENANT_ID`, `XRMTOOLS_TEST_CLIENT_SECRET` (app-only client secret, System Administrator application user) |

## Design

### A separate test project

`src/XrmTools.Cli/LiveTests/XrmTools.Cli.LiveTests.csproj` is an xUnit v3 executable, like `XrmTools.Cli.Tests`. It has its own `[assembly: AssemblyFixture]` and serial execution. It is in `XrmTools.Cli.slnx`, so it always compiles, but not in `src/XrmTools.slnx`. The Visual Studio solution build and VSIX are therefore unaffected.

A separate assembly was chosen over a trait in the existing suite for three reasons:

- The offline suite never contains code that reads credentials.
- The assembly fixture can fail the whole run closed.
- Live tests can run serially without slowing the parallel offline suite.

The project references the CLI project, so the real `xrmtools.exe` apphost sits beside the tests. `InternalsVisibleTo` entries were added to the CLI and Runtime projects so the tests can call Runtime services that are not yet public commands. Those two `InternalsVisibleTo` lines and the `XrmTools.Cli.slnx` project entry are the only changes to production projects; no production source file changed.

| File | Purpose |
| --- | --- |
| `LiveSettings.cs` | Hard-coded sandbox identity, opt-in switch, the `[LiveFact]`/`[LiveTheory]` attributes and `LiveSafetyException` |
| `LiveSandbox.cs` | Fail-closed assembly fixture: credential loading, organization verification, isolated CLI home, CLI runner, redaction checks |
| `LiveHttpRecorder.cs` | `DelegatingHandler` that enforces the read-only allow list and records request counts and network/local timing |
| `LiveConnectionTests.cs` | Authentication, WhoAmI, envelopes, `env test`, profile lifecycle, cold-start decomposition |
| `LiveMetadataTests.cs` | Table catalog, projections, relationships, keys, choices, column details, OData CSDL, solution discovery |
| `LiveQueryTests.cs` | SQL and FetchXML validation and execution, equivalence, paging, joins, parameters, output formats, structured errors |

### Opt-in and skip semantics

- **Without `XRMTOOLS_LIVE_TESTS=1`:** every test is skipped through xUnit's `SkipUnless`. The fixture returns immediately without reading credentials or opening connections.
- **With it:** a missing credential, authentication failure, organization mismatch or failed CLI profile verification throws during fixture initialization, so every test **fails** rather than skipping. The verifier also treats any skipped live test as a failure.

### Safeguards

| Requirement | Implementation | Verified by |
| --- | --- | --- |
| Isolated profile storage | Each CLI process gets a fresh `Directory.CreateTempSubdirectory("xrmtools-live-")` as `XRMTOOLS_HOME`. The runner refuses any home outside the temporary folder. Directories are deleted on dispose. | The lifecycle test shows a new home starts empty; `env test` persists nothing |
| Never use the developer's selected environment | Before starting the CLI, the runner removes **every** inherited `XRMTOOLS_*` variable (`XRMTOOLS_HOME`, `XRMTOOLS_CLIENT_ID`, `XRMTOOLS_TENANT_ID`, `XRMTOOLS_VS_HOST`, …). It then passes only the three test credentials and the isolated home. In-process tests never use the CLI profile store. Queries pass an explicit `--env`. | Code review; isolated `env list` |
| Verify organization URL and ID; fail closed | Before any other work the fixture runs: (1) `WhoAmI` and compares `OrganizationId`; (2) `RetrieveCurrentOrganization` and compares `Detail.OrganizationId` plus the host of the organization's own `WebApplication` endpoint. It then creates the CLI profile and requires `env whoami` to report the same organization. Redirects are disabled. | Deliberately wrong expected ID: all tests failed with `LiveSafetyException` after one WhoAmI request |
| Strictly read-only | `LiveHttpRecorder` allows only HTTPS `GET` to `<org>/api/data/v9.2/…` and `GET`/`POST` to `login.microsoftonline.com` (token endpoint). Anything else throws and is recorded as a violation. CLI commands used are read-only (`env`, `sql validate/explain/translate/run`, `fetchxml run`), and queries stay below the length that would switch FetchXML to `$batch`. | No violations recorded; the solution count was unchanged across runs |
| No credentials or tokens in output | Every CLI stdout/stderr is checked for the client secret, `Bearer ` and JWT prefixes (`eyJ0eX`, `eyJhbG`). The whole isolated profile directory is scanned the same way. Metrics record only method, a GUID-masked path without query string, status, timings and byte counts. Tests query solution/publisher/business-unit metadata rather than business records. | An invalid, distinctive secret run: authentication failed closed and the value never appeared in test output |
| No credentials for normal builds/tests | Credentials are read only inside the opted-in fixture. | Offline CLI suite and default live run below |

The sandbox identity is deliberately hard-coded in `LiveSettings`. There is no environment override for the URL or organization, so a mis-set variable can never point the suite at another environment. Retargeting means editing one reviewed file.

## Coverage

| Area | Path | Tests |
| --- | --- | --- |
| Authentication and WhoAmI | Runtime + CLI | New-token and cached-token WhoAmI with request classification; `env whoami -f json` and `--include-meta` (envelope `data` byte-identical to direct JSON; `meta.environment`, `durationMs`) |
| Profile lifecycle | CLI | `env add` → `list` → `use` → `whoami` (current) → `rename` (keeps current) → explicit `--env` → `remove` → no-current error; `env test` validates an unsaved profile without persisting it; the profile directory contains no secret |
| Table metadata | Runtime | Catalog uniqueness and standard entity sets (with and without display names); `Full` projection: primary ID/name, attribute types and type names, N:1 `primarycontactid`→`contact`, 1:N `contact.parentcustomerid`, N:N intersect names, keys; cache hit issues 0 requests |
| Projection request counts | Runtime | 1-column and 12-column-with-relationships projections each issue exactly **one** request (Phase 2A acceptance scenario 5) |
| Generation metadata | Runtime + CodeGeneration | Complete account/contact and six Equipment Rental projections; named typed subsets; choice values, labels and descriptions; Customer/Lookup targets; string and date constraints; bounded request concurrency; SDK message request/response descendants; Custom APIs when deployed |
| Option sets and column details | Runtime | `statecode` values {0,1} via type discovery; status and picklist options with unique values; non-choice column yields none; column details; date behaviors; string lengths |
| Alternate keys | Runtime | Global key query parsed; for the first table exposing keys, groups equal the table projection's keys (477 sandbox tables expose keys) |
| OData CSDL | Runtime | One request; `accounts` resource, columns including `_primarycontactid_value`, navigation `primarycontactid`→`contact`, key shape, unbound `WhoAmI` function; catalog entity sets for four tables present in the CSDL |
| SQL / FetchXML | CLI | `sql validate`, `explain -f json`, `translate -f xml`; SQL, hand-written FetchXML and translated FetchXML return identical `(solutionid, uniquename, ismanaged)` rows; SQL `COUNT(*)` equals FetchXML aggregate count |
| Paging | Runtime | `FetchXmlRun` traverses all `solution` rows at 200 per page with paging cookies: no gaps or duplicates, row total equals the aggregate count, one request per page |
| Joins and parameters | CLI | `solution JOIN publisher` returns prefix `xrmt` in an envelope with `meta.count = 1`; `--param name=…` binding |
| Output formats | CLI | JSON, NDJSON, CSV, Markdown and `-o file.json` (stdout empty) against live rows |
| Structured errors | CLI | Six failures (below): exit code, `error.code`, `message`, `retryable`, `httpStatus` + GUID `correlationId` for HTTP failures, empty stdout except after the late row assertion |
| Solution discovery | Runtime + CLI | Explorer solution list (sorted) contains `XrmToolsIntegration`; SQL join confirms publisher prefix |

## Setup and execution

Prerequisites: the .NET 11 SDK, network access to the sandbox and Entra, and the three `XRMTOOLS_TEST_*` variables in the Windows user scope. Neither the fixture nor the verifier prints their values.

```powershell
# From src/XrmTools.Cli — direct run (credentials are loaded from the user scope automatically)
$env:XRMTOOLS_LIVE_TESTS = '1'
$env:XRMTOOLS_LIVE_METRICS = "$PWD\..\..\artifacts\live\metrics.jsonl"   # optional JSON-lines timings
dotnet run --project LiveTests/XrmTools.Cli.LiveTests.csproj -c Release -- -showLiveOutput

# Through the product verifier (repository root)
pwsh -File tools/Verify-XrmTools.ps1 -IncludeLiveTests                       # full build, tests, VSIX checks + live
pwsh -File tools/Verify-XrmTools.ps1 -NoBuild -SkipTests -IncludeLiveTests   # VSIX checks + live only
```

`-IncludeLiveTests`:

1. Checks that the variables exist (process or user scope) without reading their values into the script.
2. Builds the live project and runs it with `XRMTOOLS_LIVE_TESTS=1`.
3. Writes `artifacts/verify/live/XrmTools.Cli.LiveTests.xml` and `metrics.jsonl`.
4. Fails on any failure, error or skip.

The switch is independent of `-SkipTests`.

## Results

Run on Windows 11 ARM64 with .NET SDK 11.0.101 / runtime 11.0.1, Release build, from the development workstation to the US sandbox.

| Run | Result |
| --- | --- |
| Offline CLI suite (`XrmTools.Cli.Tests`, no credentials in environment) | 1,223 total: 1,222 passed, 1 skipped (optional OASIS ABNF corpus); unchanged |
| Live project, not opted in | 23 total, 23 skipped, 0.25 s |
| Live project, opted in (4 complete runs, including one through the verifier) | 23/23 passed each time (22 in the first run, before the cold-start test was added); 44–55 s |
| Negative: invalid secret | Fixture failed; all tests failed, none skipped; the secret value never appeared |
| Negative: wrong expected organization ID | `LiveSafetyException` after the first WhoAmI; no CLI process or query ran |
| `Verify-XrmTools.ps1 -NoBuild -SkipTests -IncludeLiveTests` | Exit 0: VSIX inspection, both payload smoke tests and the live step passed |
| `XrmTools.Cli.slnx` Release build | 0 errors; only the existing nullable warnings in shared files |

### Timing

The table shows medians of three complete runs. *Network* is time to response headers plus time spent waiting on response-body reads. *Local* is the remainder: JSON/XML parsing, projection and test overhead. *Headers* alone covers the server and round-trip time. Bytes are decompressed body bytes.

| Runtime operation | Requests (Dataverse + auth) | Elapsed ms | Headers ms | Network ms | Local ms | Bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| WhoAmI, cached token | 1 + 0 | 188 | 184 | 184 | 4 | 282 |
| WhoAmI, new token (warm connections) | 1 + 1 | 291 | 278 | 278 | 8 | 2,161 |
| WhoAmI, cold connections + new token | 1 + 1 | 699 | 696 | 696 | 2 | 2,158 |
| Table catalog with display names | 1 | 580 | 559 | 562 | 18 | 1,113,404 |
| Table catalog without display names | 1 | 323 | 320 | 321 | 2 | 431,473 |
| `account` full projection | 1 | 290 | 285 | 286 | 3 | 307,984 |
| `account` 1 column / 12 columns + relationships | 1 / 1 | 219 / 219 | 193 / 216 | 193 / 216 | 21 / 4 | 602 / 33,435 |
| `account` projection, cached | 0 | 0.3 | – | – | 0.3 | 0 |
| Choice options `account.statecode` | 2 | 410 | 395 | 395 | 13 | 3,275 |
| Alternate keys, all tables | 1 | 459 | 441 | 445 | 10 | 307,810 |
| OData `$metadata` (warm server cache) | 1 | 1,630 | 281 | 1,317 | 329 | 22,151,861 |
| Explorer solution list | 1 | 202 | 192 | 192 | 9 | 11,892 |
| FetchXML paging, 876 rows at 200/page | 5 | 1,037 | 992 | 994 | 43 | 76,538 |

| CLI command (separate process) | Median wall ms | In-command ms (`meta.durationMs`) |
| --- | ---: | ---: |
| `--version` | 75 | – |
| `env list` / `env add` / `env use` (offline) | 99–122 | 45 (`env list`) |
| `env whoami` | 975 | 908–966 |
| `env test` (unsaved) | 992 | – |
| `sql validate` / `explain` / `translate` | 1,036–1,087 | – |
| `sql run` | 1,337 | 1,160–1,381 |
| `fetchxml run` | 1,267 | – |
| Local failure (`env whoami --env missing`) | 119 | – |

### Interpretation

- **Round-trip latency dominates.** Each Dataverse request from this workstation costs about 185–200 ms before any work, and local processing is single-digit milliseconds for most metadata responses. Request count, not client CPU, is the main performance lever for live use.
- **The fixed per-process cost is network setup, not process start-up.** Process start-up and shutdown are about 60–80 ms: wall time minus `durationMs`, consistent with `--version` at 75 ms.
  - A CLI WhoAmI spends about 940 ms in-command.
  - The in-process cold-connection WhoAmI (DNS and TLS to Entra and Dataverse, plus a new token) accounts for about 700 ms of that.
  - The remaining roughly 240 ms is first-call initialization in a fresh process (JIT, MSAL and HTTP stack).
  - A token alone costs about 100 ms over warm connections (291 vs 188 ms).
  - App-only tokens are not cached across CLI processes, but reusing connections matters more. The persistent backend used by the VSIX already amortizes both.
- **`sql run` costs about 1.3 s.** That is cold setup plus one metadata request and one query request.

## Synthetic versus live discrepancies

1. **CSDL scale (significant).**
   - Phase 1E's largest realistic synthetic CSDL was 706,824 bytes for 500 entities, parsed in about 4 ms.
   - The sandbox's `$metadata` is **22.15 MB with 1,933 entity sets**, about 31× larger, and takes about 330 ms to parse locally.
   - Dataverse gzip-compresses it to 1.51 MB on the wire, and the CLI's HTTP stack already requests compression.
   - The **first** request after a quiet period waited **8.5–9.1 s for response headers** while Dataverse generated the document server-side. Warm requests waited about 0.28 s for headers and 1.5–1.6 s in total.
   - Cold OData language-server start-up against a real environment is therefore dominated by server-side CSDL generation. Synthetic benchmarks cannot show this.
   - Recommendation for a later phase: benchmark CSDL parsing with a captured real-scale document (about 22 MB), and consider persisting CSDL across processes keyed by organization version.
2. **No network latency in synthetic HTTP tests.** Phase 1E/1H HTTP benchmarks measured microseconds per operation. Live requests cost about 190 ms each, so a 2-request operation (for example, choice options by column, which discovers the attribute type first) is user-visible. This confirms the Phase 1H-1 design goal of one request per projection; it was verified live.
3. **FetchXML results include the primary key implicitly.** Dataverse returns `solutionid` even when only other attributes are requested. `fetchxml run` passes rows through unchanged, while `sql run` returns exactly its projection. Both behaviors are intentional and covered by the equivalence test, which compares the projected columns.
4. **Display names multiply catalog payloads.** The table catalog is 1.11 MB with display names versus 0.43 MB without (2.6×, about 260 ms more). This supports the language servers' existing `includeDisplayNames: false` path.
5. **Everything else matched the synthetic tests:**
   - SQL and FetchXML equivalence, aggregate counts, paging-cookie traversal (5 pages, no duplicates), envelope shape (`meta.count`, `meta.environment`, `meta.durationMs`) and stdout/stderr separation.
   - The late-failure contract: a failed `--expect-rows` assertion exits 9 after already streaming an incomplete JSON array, exactly as documented in Phase 2B.2.
   - Choice, date behavior and key parsing.

## Contract observations (not changed)

Live errors map to the Phase 2B.2 implementation, but two deserve a contract decision. Phase 2A defines exit **6** as validation failure, and nothing currently produces it.

| Scenario | Exit | Code | Question |
| --- | ---: | --- | --- |
| `sql validate` with an unknown column (metadata validation) | 2 | `query.invalid_sql` (with location) | Should metadata validation failures be exit 6 (validation) rather than 2 (syntax)? |
| `fetchxml run` with an unknown attribute (Dataverse HTTP 400) | 7 | `dataverse.failed` | Should recognizable Dataverse validation errors map to 6 rather than 7? |
| `sql run` / `fetchxml run` with an unknown table (HTTP 404) | 5 | `dataverse.not_found` | Consistent with Phase 2A scenario 4 |
| `--expect-rows` mismatch | 9 | `query.assertion_failed` | Consistent |
| Unknown profile | 5 | `env.profile_not_found` | Consistent |
| No current environment | 2 | `cli.invalid_configuration` | Consistent |

The tests assert today's values so that any change is deliberate. The README's "Run against Dataverse" exit-code table (0/2/1/130) predates Phase 2B.2 and should be aligned with these values when the documentation is next revised.

## Remaining work

- **Writes are out of scope.** Create/update/delete, registration and solution changes need a separate milestone with its own safeguards: dedicated test-owned records, cleanup and a write allow list.
- **Paging scale.** Phase 2A acceptance scenario 6 (more than 5,000 rows) cannot be exercised read-only unless the sandbox holds such a table. Paging was verified at 876 rows.
- **SQL grammar items flagged "requires live verification".** These include `valueof` null operands, relative-date ranges and fiscal boundaries. They are read-only and good next candidates, but need sandbox data with known values.
- **Per-process latency.** A cross-process app-token cache and the CSDL persistence noted above would reduce the per-invocation cost; this is a design topic for later.
- **CLI request counts** are inferred from the equivalent in-process operations; the CLI exposes no request telemetry. Process measurements cover wall and in-command time only.
- **CI.** CI does not run the live suite. Adding it requires a protected environment secret and a scheduled or manual workflow.
- **Interactive sign-in and Visual Studio.** Interactive (user) authentication, WAM and the VSIX against the sandbox were not exercised.
- **Pre-existing state.** The MessagePack advisory warnings and the nullable warnings in shared files are unchanged.

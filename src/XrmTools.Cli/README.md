# Xrm Tools CLI

`xrmtools` manages Dataverse connections and hosts the OData language server.

## Build and run

Install the .NET 11 SDK. Run the commands below from `src/XrmTools.Cli` so the CLI's `global.json` selects the SDK. The CLI has its own solution and can be built without Visual Studio.

```sh
dotnet build XrmTools.Cli.slnx -c Release
dotnet Tests/bin/Release/net11.0/XrmTools.Cli.Tests.dll
dotnet run --project Cli -c Release --no-build -- --help
```

The Windows VSIX includes `xrmtools.dll` and a private copy of Microsoft's .NET runtime for both x64 and ARM64. Visual Studio chooses the runtime for its process architecture and runs the DLL with that runtime's `dotnet.exe`. Installing the extension does not require a separate .NET runtime or SDK. VSIX builds download and verify the Windows runtime archives pinned in `XrmTools/IncludeCliInVsix.targets`.

For standalone use, choose a runtime identifier for your machine. For example, use `win-x64`, `win-arm64`, or `win-x86` for a Windows executable. To publish and test a standalone x64 Windows build locally, run:

```powershell
dotnet publish Cli/XrmTools.Cli.csproj -c Release -r win-x64 --self-contained -o out/payload
./Test-Payload.ps1 -CliPath ./out/payload/xrmtools.exe
```

### Live Dataverse tests

`LiveTests/XrmTools.Cli.LiveTests` is an opt-in, read-only suite for the dedicated Xrm Tools sandbox. Without `XRMTOOLS_LIVE_TESTS=1`, every test skips and no credentials are read. With it, the suite loads `XRMTOOLS_TEST_CLIENT_ID`, `XRMTOOLS_TEST_TENANT_ID` and `XRMTOOLS_TEST_CLIENT_SECRET` from the process or Windows user scope. It verifies the sandbox's organization ID and URL before any test runs, and fails instead of skipping on a missing credential or mismatch. CLI runs use temporary `XRMTOOLS_HOME` directories. See `docs/cli-v3/phase-2b-2b.md`.

```powershell
$env:XRMTOOLS_LIVE_TESTS = '1'
dotnet run --project LiveTests/XrmTools.Cli.LiveTests.csproj -c Release
```

## Configure Microsoft Entra

When `XRMTOOLS_TENANT_ID` is unset, login discovers the Microsoft Entra tenant from the saved Dataverse URL and remembers it for WhoAmI. Set `XRMTOOLS_TENANT_ID` to override discovery. If `XRMTOOLS_CLIENT_ID` is unset, the CLI uses the same interim Microsoft Dataverse sample client ID as the VSIX (`51f81489-12ee-4a9e-aaae-a2591f45987d`). Consent and sign-in are subject to your tenant policy.

### Use your own app registration

Set `XRMTOOLS_CLIENT_ID` to override the sample registration:

1. Register an application in the Microsoft Entra tenant that owns the Dataverse environment. A single-tenant registration works for this setup. Copy the **Application (client) ID** and **Directory (tenant) ID**.
2. Under **Authentication**, add the **Mobile and desktop applications** platform and register `http://localhost` for system-browser sign-in. For optional device-code sign-in, also set **Allow public client flows** to **Yes**. Your organization's Conditional Access policies must permit device code.
3. Under **API permissions**, add **Dynamics CRM → Delegated permissions → user_impersonation**. Grant consent according to your tenant policy. Sign in with a work or school account that has access to the Dataverse environment.
4. Set the two IDs in the shell that runs the CLI. Use the same IDs for login and subsequent WhoAmI calls.

For PowerShell:

```powershell
$env:XRMTOOLS_CLIENT_ID = '<application-client-guid>'
$env:XRMTOOLS_TENANT_ID = '<directory-tenant-guid>'
```

For bash or zsh:

```sh
export XRMTOOLS_CLIENT_ID='<application-client-guid>'
export XRMTOOLS_TENANT_ID='<directory-tenant-guid>'
```

[Microsoft Entra device-code flow](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/device-code-flow) · [Dataverse OAuth configuration](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/authenticate-oauth)

### App-only authentication for automation

Create a Microsoft Entra app registration for the workload. In the Power Platform admin center, add that app as an application user in the target Dataverse environment and assign the security roles it needs.

Choose an environment-variable prefix for each identity, such as `DEV`, `QA`, or `PROD`. For `--credentials DEV`, set `DEV_CLIENT_ID` and `DEV_TENANT_ID` to the app and tenant GUIDs. If `DEV_TENANT_ID` is absent, `env add` uses `XRMTOOLS_TENANT_ID`. A profile saves the resolved IDs, auth method, and prefix. Credential values are read when `whoami` runs, so changing a credential does not require re-adding the profile. Prefixes may contain up to 64 ASCII letters, digits, or underscores and must start with a letter or underscore. Match the environment variables' capitalization on case-sensitive platforms.

| `--auth` | Entra setup | Runtime credential with prefix `DEV` |
| --- | --- | --- |
| `client-secret` | Create a client secret under **Certificates & secrets**. | Inject the secret **value** as `DEV_CLIENT_SECRET` from your CI secret store. |
| `certificate` | Upload the public certificate under **Certificates & secrets**. | Set `DEV_CLIENT_CERTIFICATE_PATH` to a PKCS#12 file (`.pfx` or `.p12`) with an RSA private key. Set `DEV_CLIENT_CERTIFICATE_PASSWORD` if the file is password-protected. On Windows, the path also accepts `Cert:\CurrentUser\My\<thumbprint>` or `Cert:\LocalMachine\My\<thumbprint>`. Use the 40-character hexadecimal thumbprint and give the CLI's account access to the private key. A store path needs no password. |
| `federated` | Add a federated identity credential that matches the workload token's issuer, subject, and audience. Use `api://AzureADTokenExchange` as the audience for Microsoft Entra public cloud. | Set `DEV_FEDERATED_TOKEN_FILE` to a file containing a fresh OIDC token from your workload identity provider. |

For example, with the IDs set for each prefix, add app-only profiles and choose one for subsequent commands:

```powershell
xrmtools env add dev --url $devUrl --auth client-secret --credentials DEV
xrmtools env add qa --url $qaUrl --auth certificate --credentials QA
xrmtools env add prod --url $prodUrl --auth federated --credentials PROD
xrmtools env use qa
xrmtools env whoami --format json
xrmtools env whoami --env prod --format json
```

App-only `env add` saves without signing in. The first profile becomes current; use `--use` to select a later one. `--login` is not valid for applications. Set the runtime credential variables before running `whoami`. To test a Windows store certificate for the example above, set `$env:QA_CLIENT_CERTIFICATE_PATH = 'Cert:\CurrentUser\My\<thumbprint>'` in the shell running the CLI.

App-only authentication acquires a token for the organization's `/.default` scope. Query requests can reuse that token. Check that `whoami` exits 0 with one JSON object on stdout and that its `userId` matches the Dataverse application user's ID. In an isolated process without the credential variable, expect exit 3 with `auth.credential_missing` on stderr and empty stdout. App-only authentication never falls back to user sign-in.

Keep credential files private to the account or job running the CLI. On macOS, .NET uses a temporary keychain to import the PKCS#12 certificate. App-only credentials and tokens are kept out of profile files and the delegated sign-in cache.

URL-only profiles use user sign-in. To use both a user account and an application identity against the same Dataverse URL, create two named profiles and select the appropriate one with `--env` or `env use`.

- [Manage Dataverse application users](https://learn.microsoft.com/en-us/power-platform/admin/manage-application-users)
- [Microsoft Entra workload identity federation](https://learn.microsoft.com/en-us/entra/workload-id/workload-identity-federation)
- [Microsoft Entra client credentials flow](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-client-creds-grant-flow)

## Command reference

Use `xrmtools <resource> <action>`. Angle brackets indicate a required value. Square brackets indicate an optional flag or option.

### Dataverse SQL

Save a query as `accounts.xsql`:

```sql
SELECT TOP 10 a.accountid, a.name
FROM account AS a
WHERE a.statecode = 0
ORDER BY a.name, a.accountid
```

```sh
xrmtools sql validate accounts.xsql --env dev
xrmtools sql explain accounts.xsql --env dev --format json
xrmtools sql translate accounts.xsql --to fetchxml --env dev -f xml
xrmtools sql run accounts.xsql --env dev
xrmtools sql run accounts.xsql -e dev -o accounts.csv
xrmtools sql validate -q "SELECT name FROM account"
xrmtools sql lsp --stdio
```

In Visual Studio, open the file in the Xrm Tools SQL editor and choose an environment. Use **Explain** to see which operations go to Dataverse and **View FetchXML** to see the formatted translation above the results grid. Press **Ctrl+Shift+E** or use **Execute Dataverse SQL** in the results pane. An editor selection runs as a standalone query.

Start a query with **Generate Dataverse SQL query** on a table in Dataverse Explorer. Drop a column from a table in the query to add it to `SELECT`. To add an `INNER JOIN`, drop a related table over the existing table name or drag a direct relationship from either table's **Relations** list. If there are multiple direct relationships for a table drop, choose one from the menu. Type `=` in a choice comparison to get Dataverse choice labels. Selecting a label inserts its numeric value. Use **Format Document** to lay out the clauses, and right-click the results pane to move it to the right or bottom.

See the [Writing Dataverse SQL Queries · XrmTools Wiki](https://github.com/rezanid/xrmtools/wiki/Writing-Dataverse-SQL-Queries) for supported syntax, limits, and worked examples covering parameters, joins, `DISTINCT`, `EXISTS`, aggregates, relative dates, fiscal periods, and current-user filters.

To generate a plugin helper in Visual Studio, select a Dataverse environment and use the SQL results toolbar's **Enable SQL code generation** icon on an `.xsql` file in a C# project. It sets the file's **Custom Tool** to `XrmTools SQL Generator`; use the icon again to disable it and remove the generated file. An existing different Custom Tool is not replaced. You can also set and run the Custom Tool manually. For the opening example in `Accounts.xsql`, call `service.QueryAccounts()` from your plugin. The generated method uses the project's Dataverse SDK and accepts typed values at runtime for queries with parameters.

Explain and translate read table metadata when needed and do not request business rows. `sql run -f json` writes a JSON array with projected columns in query order. Missing values appear as `null`. Use `sql translate -f xml` for native FetchXML or `-f json` for the `fetchXml` property in an object. If no profile is selected, validation checks syntax and reports that it could not check Dataverse metadata. SQL and FetchXML commands take exactly one query source: a file, `-` for stdin, or `--query` / `-q` for inline text.

| Command | Behavior |
| --- | --- |
| `xrmtools env add <name> --url <url> [--login] [--use] [--auth <mode> --credentials <prefix>]` | Save locally. Select only the first profile automatically. `--use` selects explicitly. `--login` requests delegated sign-in after saving. |
| `xrmtools env test <name>` | Verify a saved profile with silent authentication and WhoAmI, without selecting it. |
| `xrmtools env test [<name>] --url <url> --auth <mode> --credentials <prefix>` | Test an isolated application draft without saving. A delegated draft cannot borrow a saved session or open a browser; sign in explicitly to a saved profile instead. |
| `xrmtools env rename <profile> <new-name>` | Change the display name without losing selection or sign-in. |
| `xrmtools env list` | List saved names and URLs. The terminal table marks the current environment with `*`; JSON exposes `isCurrent`. |
| `xrmtools env use <name>` | Select a saved profile for subsequent commands. |
| `xrmtools env remove <name> [--yes]` | Confirm removal of the profile and its local sign-in, or pass `--yes` / `-y`. A removed selection is cleared without fallback. External credentials are untouched. |
| `xrmtools env login [--env <name>] [--method <method>]` | Sign in to the specified or current user profile. Methods are `browser`, `device-code`, and `wam`. Omit the option to use the system browser. |
| `xrmtools env logout [--env <name>]` | Clear the local CLI sign-in for the specified or current user profile. The profile remains selected. Windows broker accounts and Entra sessions remain available. |
| `xrmtools env whoami [--env <name>] [--format <format>]` | Show identity for the specified or current environment using that profile's authentication settings. Formats are `text` (default) and `json`. |
| `xrmtools odata lsp --stdio` | Host the OData language server for an editor over standard I/O. |
| `xrmtools fetchxml lsp --stdio` | Host the offline FetchXML diagnostic server over standard I/O. |

Run `xrmtools --help` for grouped resources or add `--help` / `-h` to a resource or action. Use `--help -f json` for the machine-readable catalogue, and `xrmtools sql run --schema` for its normalized input and per-format output JSON Schemas. Discovery and `--version` do not read profiles or connect to Dataverse. `lsp --stdio` and `backend serve` are editor transports, not public catalogue actions.

| Environment variable | Purpose |
| --- | --- |
| `XRMTOOLS_CLIENT_ID` | Override the default Entra public client ID with your app registration's GUID. |
| `XRMTOOLS_TENANT_ID` | Override Dataverse tenant discovery with the Entra tenant GUID or supply the fallback tenant for app-only profiles. |
| `XRMTOOLS_HOME` | Override the CLI data directory with an absolute path. |

## Run FetchXML

```text
xrmtools fetchxml run <file> [--env <name>] [--param <name=value>]...
    [--params-file <file.json>] [--format <table|json|ndjson|csv|markdown>]
    [--output <path>] [--expect-rows <count>]
```

Use the same query file you edit in Visual Studio. The command uses the selected profile by default,
follows Dataverse pages, and honors a `top` limit or an explicit starting page and paging cookie.

```bash
xrmtools fetchxml run accounts.fetch --param city=Brussels --param "accountName=Contoso Belgium"
xrmtools fetchxml run accounts.fetch --env qa --format csv --output accounts.csv
```

Repeat `--param` for scalar overrides. A flat JSON parameter file can supply both scalar values
and XML fragments. The query declares the type using `{{name}}` in an attribute or
`<param name="name" />` for a fragment.

```json
{
  "city": "Brussels",
  "extraFilter": "<filter><condition attribute=\"statecode\" operator=\"eq\" value=\"0\" /></filter>"
}
```

Command-line scalar values override the parameter file. A scalar without a supplied value needs an
inline default such as `{{city:Brussels}}`. An omitted XML fragment uses the contents of its
`<param>` element, which can be empty. Parameter names are case-sensitive.

For CI, configure an [app-only profile](#app-only-authentication-for-automation), name it explicitly,
and optionally check the exact number of returned rows.

```bash
xrmtools fetchxml run invalid-records.fetch --env ci --expect-rows 0
```

The command never prompts. A row-count mismatch exits `9`.
`--expect-rows` counts the returned rows, including any query limit. A query with `top="1"`
can check existence but cannot prove uniqueness.

## Output and errors

Commands default to human-readable output on a terminal and JSON when stdout is redirected.
Use `--format` / `-f` to override the default. `--output` / `-o` writes to a file instead
of stdout and infers the format from a supported extension (`.json`, `.ndjson`, `.jsonl`,
`.csv`, `.md`, `.markdown`, `.xml`, `.fetchxml`, `.txt`). Specify `--format` when no supported
format can be inferred. For JSON, `--include-meta` wraps the normal result in `data` and
appends execution metadata in `meta`.

Errors and sign-in instructions go to stderr. JSON and NDJSON modes write a structured error
as the final stderr line. Always check the exit code: a streaming failure can leave partial
stdout, and JSON may be incomplete. A file destination is replaced only after successful
execution and any assertions.

| Exit | Meaning | Examples of `error.code` |
| ---: | --- | --- |
| 0 | Success | |
| 1 | Unexpected or local I/O failure | `cli.unexpected`, `file.io_error`, `output.broken_pipe` |
| 2 | Invalid arguments, configuration or query syntax | `cli.invalid_arguments`, `cli.invalid_configuration`, `query.invalid_sql`, `query.invalid_fetchxml` |
| 3 | Authentication required or failed | `auth.sign_in_required`, `auth.token_rejected`, `auth.rejected_app`, `auth.credential_missing`, `auth.credential_invalid`, `auth.credential_rejected`, `auth.method_unavailable`, `auth.storage_unavailable`, `auth.failed` |
| 4 | Access denied | `auth.policy_denied`, `dataverse.forbidden`, `file.access_denied` |
| 5 | Not found | `env.profile_not_found`, `dataverse.not_found`, `file.not_found` |
| 6 | The query parsed but failed validation | `query.validation_failed` |
| 7 | Dataverse or identity provider failure | `dataverse.failed`, `dataverse.throttled`, `dataverse.aggregate_limit`, `dataverse.environment_disabled`, `dataverse.paging_failed`, `auth.provider_unavailable`, `auth.tenant_discovery_failed` |
| 8 | Network failure or timeout | `network.failed`, `network.timeout` |
| 9 | Assertion failure | `query.assertion_failed` |
| 10 | Conflict | `env.profile_conflict`, `dataverse.conflict`, `auth.binding_changed`, `auth.sign_in_in_progress` |
| 130 | Cancelled | `cli.cancelled` |

Exit 2 covers failures found without contacting an environment, such as SQL that `sql validate`
rejects without a selected environment, or FetchXML without an entity. Exit 6 covers a query that
parsed but was rejected while binding it to table metadata, or by Dataverse query validation, for
example an unknown column.

The error object always has `code`, `message`, `suggestions`, and `retryable`. `retryable` means
the **whole command** is safe to repeat without intervention. A transient error after streaming rows
to stdout, saving a profile or starting interactive authentication is not retryable, and neither is
any error whose `outcome` is `unknown`. A failed atomic
file export does not publish partial rows. The CLI does not automatically replay a failed request.
When known, the error also has
`httpStatus`, `correlationId`, `retryAfterSeconds`, `location` (`line` and `column` in the query),
`outcome` and `reason`. `outcome` is present once the command resolved an environment: `notDispatched`
(no request reached Dataverse), `responded` (Dataverse answered every request sent) or `unknown` (a
request may have reached Dataverse without an answer; check its effect before repeating it). For sign-in, `reason` explains why interaction is needed: `noSession`,
`accountUnavailable`, `accountAmbiguous`, `interactionRequired`, `additionalAction`,
`consentRequired`, or `passwordExpired`. `provider` (`entra` or `dataverse`) identifies the service
that reported `providerCode`, such as the Entra OAuth error `invalid_client` or a Dataverse code like
`0x80041103`. `entraCodes` lists numeric `AADSTS` codes. Provide them with the correlation ID when
asking an administrator for help. Diagnostics omit remote messages, tokens, credential values,
raw bodies and unrecognized OAuth codes. A missing credential's reference name is shown only for
simple identifiers in local terminal text. Otherwise `reason` identifies `environmentVariable`
or `windowsCredential`, with guidance for the configured method.

```json
{"error":{"code":"auth.sign_in_required","message":"Sign-in is required for environment 'Contoso Dev'.","suggestions":["Run 'xrmtools env login --env \"Contoso Dev\"' and retry."],"retryable":false,"reason":"noSession"}}
```

`auth.sign_in_required` means silent acquisition needs user interaction. `auth.token_rejected`
means Dataverse already received and rejected the delegated token (HTTP 401). Neither is a reason
to retry automatically. For `auth.rejected_app`, check the application user and tenant rather than
running `env login`. For HTTP 403, check authorization rather than refreshing the token.

Only `env login` and `env add --login` can start interactive authentication in the standalone CLI.
Ordinary commands renew silently or return a structured failure. Application credentials never fall
back to user sign-in. There are no interaction-policy flags.

`env remove` prompts on stderr only in a human terminal. JSON, file output or redirected streams
require `--yes` / `-y` (otherwise `cli.confirmation_required`, exit 2). Declining or EOF at the
prompt cancels removal (exit 130). An intervening profile edit or replacement requires a fresh
decision (`env.profile_conflict`, exit 10).

## OData language server

Visual Studio starts the bundled CLI when you open an `.odata` file. The server reports request-line, HTTP-version, header, variable declaration, and request-name syntax errors. It works offline without an environment profile. The CLI also provides variable and response-reference diagnostics, request execution, and response capture. The editor displays diagnostics and quick fixes and prompts for confirmation before running a document.

To check the integration in the experimental instance, open a saved `.odata` file, type `GET` on its first line, and look for the **expected METHOD URL** squiggle. Replace the line with `GET /WhoAmI` and confirm that the diagnostic clears without saving or sending a request. Close the file and verify that the server's diagnostics clear from the Error List.

The server also completes top-level Dataverse query option names such as `$select`, `$filter`, and `$expand`. To try it, type `GET /accounts({{account1_id}})?$se`, then accept `$select` to insert `$select=`. After `$select=name&`, invoke completion again to see the remaining options. Completion works offline and parses only the request URL at the cursor. The URL parser preserves path, key and query spans for future column and relationship completion.

With an environment selected in Visual Studio, the server uses the saved profile and silent authentication to load the unannotated `/api/data/v9.2/$metadata` document in the background. It shares an in-memory index across open documents using that profile. To test it, sign in through the usual Xrm Tools flow, type `GET /acc`, and invoke completion for `accounts`. Then try `GET /accounts({{account1_id}})?$select=name,_own` and check for `_ownerid_value`. Switch profiles and check for a custom table that exists in only one environment. These checks do not execute the edited requests. If sign-in is required, sign in and invoke completion again. The server retries failed loads when the profile is reselected, or on a completion request after the retry interval.

The same metadata index supplies navigation properties for `GET /contacts?$expand=parent`. After choosing `parentcustomerid_account`, type `($se` and accept `$select=`. Then type `na` for Account columns. The `$select` keyword also completes after a semicolon between options. Column completion follows one level of expansion.

The [OData URL parser design](Cli/OData/ParserDesign.md) documents how the editor builds and reuses a syntax tree. Try typing `GET /accounts?$filter=name eq` to see an incomplete-expression diagnostic. Add `'Ada'` to clear it.

To benchmark local XML parsing and warm column completion without Dataverse, run `dotnet run --project Benchmarks -c Release -- --filter '*ODataMetadataBenchmarks*'` from `src/XrmTools.Cli`. The inputs are synthetic schemas with 100 and 1,000 entity sets. Live cold-load measurements should record the selected environment, bytes transferred, time to the first entity-set and column suggestions, and whether authentication was already warm.

## Run against Dataverse
Use the actual organization's HTTPS root URL from your environment.

```sh
xrmtools env add dev --url https://contoso.crm4.dynamics.com --use
xrmtools env login --env dev
xrmtools env list
xrmtools env test dev
xrmtools env whoami --format json
```

`env add` saves by default; remove the obsolete `--no-login` from scripts. To sign in immediately, add `--login`. If sign-in fails or is cancelled, the saved profile and the selection made at save time remain in place. Retry with `env login --env dev`, not another `env add`. Adding to a nonempty list with no selection does not select a profile unless you pass `--use`.

Use `env use <name>` to switch the current environment. `env list` marks it with `*`. Use `env remove <name>` to delete a local profile and clear the selection if it was current. `env login` and `env whoami` use the current environment unless you supply `--env <name>`.

With the interim sample registration, login opens your default system browser. Use `--method browser` to select it explicitly. To sign in from another device, run `xrmtools env login --env dev --method device-code`. Device-code instructions go to stderr. WhoAmI acquires a token silently, refreshing it when possible. If Entra requires another sign-in, the error gives the login command to run. JSON mode writes one object with `userId`, `businessUnitId`, and `organizationId` to stdout on success.

Names are case-insensitive and can contain up to 64 letters, digits, spaces, hyphens, or underscores. Start the name with a letter or digit. The organization URL accepts a DNS hostname, HTTPS on the default port, and an optional trailing slash. Validation is local.

Profiles are stored under `XrmTools/Cli/profiles` in the current user's .NET local application data directory. An absolute `XRMTOOLS_HOME` overrides the CLI data directory. Use a directory private to your user. The MSAL cache is scoped by profile, app and tenant and uses Windows DPAPI, macOS Keychain, or Linux Secret Service. On Linux, sign in from a session with an unlocked Secret Service keyring and libsecret available. Sign-in fails if secure storage is unavailable.

### Upgrading an existing profile directory

Upgrade all clients sharing a home together. The first profile access converts the earlier catalog or individual profile files to version 2 in place. Configuration, credential references, order, VS import history and selection are retained. **Sign in once again for each delegated profile** with `xrmtools env login --env <name>`. The CLI never associates old name-based credentials with a new identity. Application profiles need no delegated login.

The catalog is replaced atomically under a local writer lock. Retry after an interrupted conversion; incomplete temporary files are not inputs. If the catalog is invalid or newer than supported, stop and check the version or restore a known-good configuration in an isolated home. Do not delete the catalog to force a retry: retained individual files can be stale. Older CLI builds cannot read the upgraded catalog. Use a separate home with a pre-upgrade configuration copy for rollback.

Use `env rename` to retain authentication. Changes to the organization or authentication settings retire the old sign-in, even if reverted. Recreating a deleted name never restores the old session. Removal retires the partition and deletes matching CLI cache files, not external secrets, certificate files, OS accounts or Entra sessions. Unreachable legacy and OS secure-store entries may remain. `env edit` is a [future enhancement](../../docs/cli-v3/roadmap.md#environment-profile-editing).

See [Output and errors](#output-and-errors) for exit codes.

## Windows Account Manager

To use WAM, run `xrmtools env login --env dev --method wam` in an interactive Windows terminal. Register `ms-appx-web://microsoft.aad.brokerplugin/{client-id}` under **Mobile and desktop applications** for your Entra app. The sample registration's WAM support is unverified. With a customer-owned registration, set `XRMTOOLS_CLIENT_ID` to its client ID before signing in. Later WhoAmI calls use the broker account selected during login.

Browser sign-in uses an MSAL-managed localhost callback during login. Tenant discovery follows up to three same-origin HTTPS redirects and reads the tenant GUID from the Entra redirect. It stops before contacting Entra. WAM hands interactive sign-in to Windows.

## Packaged VSIX smoke test

1. Build the VSIX with Visual Studio MSBuild and install it into a test instance. In the installed extension directory, open `cli/win-x64` or `cli/win-arm64`. Run `.\dotnet\dotnet.exe .\xrmtools.dll` in place of `xrmtools` below. Run `Test-Payload.ps1 -CliPath <path-to-xrmtools.dll>` to check profile operations against the bundled runtime without connecting to Dataverse.
2. Point `XRMTOOLS_HOME` at a fresh absolute directory. Run `env add dev --url <Dataverse-root-url> --login` and finish browser sign-in. Check the completion page and confirm `env whoami --format json` returns the three IDs.
3. Run `env logout`. Confirm `env list` still marks `dev` as current and `env whoami` asks you to sign in. Run `env login` and verify WhoAmI recovers.
4. Add a second profile with `--use`. Confirm it was selected without a login prompt, remove it with `--yes`, and confirm `env list` has no current marker. Run `env use dev` and verify WhoAmI succeeds again.
5. In Visual Studio on x64 and ARM64, open **Manage environments**, test a connection, and save it. Open an `.odata` file and run `GET /WhoAmI`. Check that suggestions include tables from the selected environment. Repeat on a test machine without a separately installed .NET 11 runtime.
6. With a broker-enabled registration, repeat sign-in using Windows Account Manager. For macOS and Linux, publish the standalone CLI and run the browser login, WhoAmI, and logout sequence with Keychain or Secret Service available.

## Manual smoke test

- Check `xrmtools --help`, `xrmtools env --help`, and `xrmtools --version`.
- Add a test environment, select it with `env use <name>`, and open a fresh shell to check that `env list` marks the profile as current. Try adding its name with different capitalization and confirm exit 10 (`env.profile_conflict`).
- Run WhoAmI before login and check stderr for the sign-in command.
- Run login and complete Entra sign-in in the browser. To test the device-code option, repeat login with `--method device-code` in a tenant that allows it. In a new process with the same data directory and any Entra overrides, run WhoAmI twice and confirm both calls return the same three IDs without a second sign-in prompt.
- Run WhoAmI with `--format json`, redirect stdout to a file, and parse it as JSON. Start another login and press Ctrl+C to check exit 130.


## OData execution protocol

OData editor clients use the same `xrmtools odata lsp --stdio` process for language services and execution. The custom JSON-RPC methods below use the `xrmtools/odata/` prefix. Use a unique session identifier for each open buffer, shared by its split views. Execution document parameters carry that session, a monotonically increasing `revision`, the current (possibly unsaved) `source`, and the selected profile name (`environment`) and `organizationUrl`. A client can supply sidecar `variables` or pass the absolute document `path` so the CLI can find the nearest sidecar. Send `updateExecutionDocument` after edits, profile changes, or start of a sidecar reload (`loading: true`). Close the session with `closeExecutionDocument`.

| Method | Editor use |
| --- | --- |
| `startRun` | Send a document snapshot, a fresh `runId`, and a zero-based request `line` for a single request. Omit the line to run the document in order. A false result means no run started. Set `signInMethod` to allow interaction during this explicit action. |
| `runProgress` | Send `session`, `runId`, and the last observed progress revision as `after` (start with `-1`). Waits for changed row status or completion. Progress carries no response bodies. |
| `cancelRun` | Cancel a run by session and ID. A request already delivered to Dataverse may still complete. |
| `runResponse` | Fetch the bounded preview and assertion results for a selected response row. The CLI retains the full body subject to its download and retention limits. |
| `exportRun` | Save a row's body, headers, raw preview, or assertions to a destination explicitly chosen by the user on the CLI host. Omit the row to export available bodies as a ZIP. Returns the number of files saved. |
| `completeReference`, `inspectReference`, `referenceDiagnostics` | Use the same document snapshot and execution session for variables, captured values, and source diagnostics. |

Explicit single-request captures are scoped to the document and authenticated identity. Run Document uses its own captures for the duration of the run. Closing a document cancels its run and releases retained responses.

## Local backend

Launch the packaged CLI as `dotnet xrmtools.dll backend serve`. The backend accepts a UTF-8 JSON object per line on stdin and emits UTF-8 JSON events on stdout. Keep stdin open for the session. Its EOF stops the server and cancels outstanding requests. Use a unique non-empty GUID in `id` for each active request. Events carry the same ID. `complete` and `error` are terminal. Send `{"id":"<request-guid>","operation":"cancel"}` to cancel an active request.

This is a private protocol between Visual Studio and the CLI bundled in the same extension, not a public API. Start with `{"id":"<guid>","operation":"hello","version":2}`. The reply is `complete` with `version: 2`. Any other version, or any request before a successful `hello`, returns `protocolMismatch` with the backend's own `version` and an instruction to reinstall or update Xrm Tools. There is no fallback protocol. A host that receives a different `version`, or no `version`, must stop using the process.

Saved profiles are addressed by `profileId`, an immutable GUID that only this protocol exposes. A rename keeps it; removing a profile and saving another with the same name and URL produces a new ID that never inherits sign-in state. Operations that target a saved profile also accept `organizationUrl` and reject the request with `profileChanged` when the profile's URL no longer matches.

| Operation | Request fields and behavior |
| --- | --- |
| `profiles.list` | Returns `catalog` with `profiles` in catalog order (each with `id`), `currentId`, `revision` and `vsixImports`. |
| `profiles.use` | Takes `profileId` and sets the CLI's current profile. Selection never changes sign-in state. A Visual Studio project or solution should supply its resolved profile explicitly to connection operations. |
| `profiles.save` | Takes the complete list of `profiles`, optional `currentIndex` into that list, and the previously read `revision`. A row with a saved `id` keeps that profile: a new name is a rename, and only an identity-related change (URL, method, client, tenant or application credential) invalidates its sign-in. A row without `id` is a new profile. Saved profiles missing from the list are removed. An unknown or repeated `id` is rejected. Commits the entire catalog in one replacement or rejects a stale revision with `profileChanged`. Omitting `currentIndex` clears the selection. |
| `profiles.import` | Takes `profiles` without `id` and optional `currentIndex`. Appends new names in input order, accepts an identical existing profile on a retry, rejects conflicting names, and preserves an existing current selection. |
| `profiles.importVsix` | Takes `profiles` without `id`, optional `currentIndex`, and a Visual Studio settings source ID in `importSource`. Imports each source once, keeps both profiles when names conflict, and returns `renamedProfiles` and the resulting catalog. |
| `profiles.test` | Takes an unsaved `profile`, optional `signInMethod` and `ownerWindow`. Returns `identity`. The draft never shares sign-in state with a saved profile. A user draft without an explicit method returns `signInRequired`; an explicit method uses an isolated draft sign-in cache. |
| `auth.prepare` | Takes `profileId`. Authenticates silently and returns an opaque `binding` to the profile, its sign-in revision and the signed-in identity, without a Dataverse request. With `verify: true` it also returns `identity` from WhoAmI, sent under that binding once and reused for later requests with the same binding. |
| `auth.signIn`, `auth.signOut` | Take `profileId`. Sign-in accepts `signInMethod` of `auto`, `browser`, `device-code`, or `wam`, and returns the new `binding`. Supply a live Windows HWND as a decimal integer in `ownerWindow` for hosted WAM. Display any `instruction` event to the user. |
| `http.send` | Takes `profileId`, `method`, and an organization-relative `path` under `/api/data/v9.2/`. Optional `headers` map names to arrays of values. Supply `upload: true` for a request body and optionally its `contentLength` in bytes. Supply a `binding` from `auth.prepare` or `auth.signIn` to send only if the profile, sign-in revision and identity are unchanged; silent token renewal for the same identity keeps a binding valid. |
| `sql.plan`, `sql.page`, `explorer.*` | Take `profileId` and the operation's own fields. |

Profiles in the protocol contain `name` and `organizationUrl`. Optional `userAuthentication` contains `clientId` and `tenantId` overrides. Optional `appAuthentication` contains `kind` (1 federated, 2 certificate, 3 client secret), `clientId`, `tenantId`, and the `credentials` prefix. For a client secret or certificate password, `appAuthentication.secretReference` can hold `source` (1 environment variable, 2 Windows Credential Manager) and `name`. Use at most one authentication object. Credential values stay out of the protocol.

For `http.send`, connect to the pipe announced in the `upload` event, stream the body, and close the pipe to mark EOF. The `headers` event carries the HTTP `status`, response headers, and the download pipe name when there is a body. Read that pipe until EOF, then check the terminal event to distinguish success from a truncated transfer. Hosts can have multiple requests in flight. Connect to local byte-mode pipes in the direction indicated by the event. The server uses current-user-only pipes and keeps bearer tokens in the backend. A transport completion preserves HTTP error status codes for the caller.

Every `error` event has `code` and a locally written `message`. When the failure concerns a saved or draft profile, `environment` names it. `outcome` states what the operation did to Dataverse:

| `outcome` | Meaning | Host rule |
| --- | --- | --- |
| `notDispatched` | No request reached the HTTP handoff. | The request may be sent again, unless the host already streamed upload content. |
| `responded` | Every request that was handed off returned response headers. | The result is known. Do not repeat a write because of the error code alone. |
| `unknown` | A request was handed off without a response, for example after a timeout, cancellation or connection reset. | Assume it may have taken effect. Never replay a write automatically. |

Codes include `signInRequired` (with `reason`, such as `noSession`, `accountUnavailable`, `additionalAction` or `consentRequired`, and `account`, the cached account's display name when known), `missingCredential` (with `credentialReference`), `wamUnavailable`, `bindingChanged` (the environment's sign-in or identity changed after the operation was prepared; with `notDispatched` the request was not sent), `profileNotFound`, `profileChanged`, `tokenRejected`, `forbidden`, `throttled` and `dataverse` (with `httpStatus`, `correlationId` and `providerCode` when Dataverse supplied them), `authenticationFailed`, `network`, `timeout`, `configuration`, `connection`, `transport`, `cancelled`, `protocolMismatch` and `internal`. Remote messages, tokens and principals never appear in events; `account` is a local display hint only, never an identity check. Visual Studio asks before starting sign-in for an explicit action, never starts it from background work, and only replays a `notDispatched` request whose content it has not streamed. Completion requests skip suggestions that require an unavailable connection.

Send a Dataverse batch as a `POST` to `/api/data/v9.2/$batch` with a multipart body and matching `Content-Type` header. `DataverseBatchContent` writes operations and change sets incrementally from .NET. The backend streams the multipart response unchanged, including the status of each operation. Clients should inspect the individual responses. The backend does not automatically replay writes or batches.

The catalog is written to `profiles/catalog.json` ([upgrade notes](#upgrading-an-existing-profile-directory)). Its format did not change for protocol version 2.

Visual Studio uses the backend bundled with the extension. It imports existing environment options once per Visual Studio settings instance. Successful imports are silent, and a notification reports naming conflicts or profiles that could not be converted. Environment-variable and Windows Credential Manager references are preserved, and migrated literal app secrets are stored in the Windows credential store. Prefer one profile per Dataverse URL for project or solution settings that store only the URL. If there are several profiles at that URL, resolution uses the first match in catalog order.
### Backend benchmarks

From `src/XrmTools.Cli`, run the dedicated BenchmarkDotNet project:

```powershell
dotnet run --project Benchmarks/XrmTools.Cli.Benchmarks.csproj -c Release -- --inProcess --filter '*RelayBenchmarks*' --job Short --artifacts out/benchmarkdotnet
```

The suite compares the direct client and the backend relay for a small GET, an 8 MiB download, an 8 MiB upload, and a multipart batch. Both paths use the same in-process HTTP stub and drain response bodies. The relay uses the production control-message format, in-memory control channels and real named pipes for the bodies. The report includes mean latency, managed allocations, and the relay ratio for each scenario. Use `--job Dry` to check setup and execution or omit `--job Short` for a longer baseline.

`--inProcess` uses the running .NET 11 runtime for BenchmarkDotNet's benchmark execution. For comparisons, run both builds on the same machine with the same job and pipe configuration. The harness prints whether the pipes use production current-user restrictions. On Windows, when the session denies access to that configuration, the harness uses default pipe permissions for the stub cases. Use a normal Windows session to measure production pipes.

The benchmark isolates steady-state relay cost. A live VSIX test is still needed to measure per-request tail latency, time to first byte, and peak memory across the two processes.

## Release performance baseline

Measured with .NET 11.0.0 on Windows ARM64. Each startup sample launched the Release apphost and captured stdout and stderr. The list had one on-disk profile. Three warm-up processes per command primed filesystem caches. WhoAmI ran inside a warmed test process with the real dispatcher, profile lookup, HTTP request construction and JSON output, an in-memory token double, and a stub HTTP handler.

| Operation | Samples | Median | P95 |
| --- | ---: | ---: | ---: |
| `--help` startup | 25 | 55.845 ms | 107.422 ms |
| `environment list` startup | 25 | 95.768 ms | 99.016 ms |
| Warm `whoami --format json` local overhead | 200 | 0.149 ms | 0.216 ms |

The startup measurements include launching the process and initializing the runtime. Listing one profile also opens and reads local profile data. The WhoAmI result excludes process startup, secure cache access, Entra token acquisition and refresh, and network latency. Windows browser sign-in was verified live. Windows WAM, macOS Keychain, and Linux Secret Service sign-in still need live verification.

Reproduce the benchmark after a Release build by setting `XRMTOOLS_MEASURE=1` and running:

```sh
dotnet Tests/bin/Release/net11.0/XrmTools.Cli.Tests.dll -trait Category=Performance -showLiveOutput
```

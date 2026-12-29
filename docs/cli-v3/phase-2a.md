# Phase 2A — Public CLI contract

**Status** — Agreed design for implementation on `feature/cli-v3`. Examples describe target behavior. See the [Phase 0 baseline](contract-baseline.md) for historical behavior and the [roadmap](roadmap.md) for sequencing. Items under “Open decisions” remain unresolved.

## Command model

Use `xrmtools <resource> <action> [arguments] [options]`. Resources are singular, commands lowercase and actions explicit. Group related resources in help without adding a grouping word to the invocation. Required resource identifiers are positional. Use named options for optional behavior. Qualify child identifiers with a dot.

```shell
xrmtools env current
xrmtools table get contact
xrmtools column get contact.firstname
xrmtools key get account.MyAlternateKey
xrmtools optionset get contact.statuscode
xrmtools optionset get crln_countrytype
xrmtools sql run contacts.xsql -e dev -p city=Ghent -f csv -o contacts.csv
```

Use one canonical spelling plus documented short options. Retire legacy spellings such as `--environment`, `sql execute` and `--output-file`. In particular, `-o` now means a destination. Update callers, examples, help and tests together. Preserve saved profiles and user data. Keep LSP and backend framing separate from public CLI formatting.

## Discovery

Generate human help, machine help and schemas from the same command definitions. Discovery must work offline without authentication. Report supported formats, arguments, constraints and available options per command.

```shell
xrmtools --help
xrmtools --help -f json
xrmtools table --help -f json
xrmtools table get --help
xrmtools table get --help -f json
xrmtools table get --schema
xrmtools --version
xrmtools doctor
```

`--schema` describes command input and output using JSON Schema, including optional envelopes. `doctor` diagnoses installation, dependencies, configuration and authentication availability with sensitive details redacted.

## Environment resolution

An environment is a Dataverse organization. A profile is a uniquely named local connection and authentication configuration. Multiple profiles may share a URL.

For operations requiring a target, use the first applicable source in this order.

1. Explicit `--env` or `-e`, accepting a profile name or organization URL.
2. The repository binding in `xrmtools.json`.
3. `XRMTOOLS_ENV`.
4. The globally selected profile.

A configured source that fails to resolve is an error. Never silently fall through. A command naming a profile directly, such as `env get dev`, operates on that profile. A target override affects one invocation only.

Normalize URL casing for scheme and host, trailing slashes and the default HTTPS port. A named profile resolves directly. For a URL, use the sole match or the global selection if it is among the matches. Otherwise prompt for a matching profile or, in unattended mode, report the matching names and suggest `-e <profile>`. Unknown profile names fail. For an unknown URL offer explicit interactive setup. Never create profiles implicitly in unattended mode.

### Repository binding

Search upward from the working directory to the repository root for `xrmtools.json`. Keep credentials, personal profile names, code generation and registration settings out of the binding. Those development settings remain in project properties and source attributes.

```json
{
  "environment": {
    "url": "https://contoso-dev.crm4.dynamics.com"
  }
}
```

`environment.url` is required for a binding. Optional `environment.organizationId` pins the expected organization for verification. A URL may be reassigned. Do not silently accept a different organization at a pinned URL.

- `xrmtools env bind dev` writes the profile's URL. Do not automatically add the organization ID.
- `xrmtools env unbind` removes the binding. Preserve unrelated configuration.
- `xrmtools env use test` changes global selection only. In this repository `table list` still targets dev. `table list -e test` explicitly targets test.
- `xrmtools env current` reports the effective environment, URL, resolution source, configuration path when applicable and resolved profile.
- For writes outside the binding, show both targets and require explicit confirmation. Unattended overrides require `--allow-env-mismatch`. Switching profiles within the same organization is not an environment mismatch. Show the effective profile before writes.
- Visual Studio may temporarily override the binding through its toolbar. Show a persistent mismatch warning and retain the same write safeguards.

## Profile management

| Command | Behavior |
| --- | --- |
| `env list` | List saved profiles and identify the global selection. |
| `env get dev` | Inspect local configuration and references without connecting or displaying resolved secrets. |
| `env add dev --url <url>` | Validate and save. `--login` requests sign-in after saving; a failed login retains the profile. Select the first profile only, or select explicitly with `--use`. Allow application profiles with references unavailable until execution. |
| `env update dev [options]` | Change supplied fields only. Cosmetic edits retain authentication; identity changes invalidate it. Remove incompatible settings on authentication-method changes. Failed updates preserve the original profile. |
| `env rename dev development` | Preserve the immutable internal ID, selection and authentication across display-name changes. |
| `env test dev` | Resolve credentials, authenticate and verify connectivity. Also support unsaved drafts, for example `env test --url <url> --auth managed-identity`. |
| `env login -e dev` | Sign in interactively. Support `--method browser`, `device-code` and `wam` where available. |
| `env whoami -e dev` | Return the authenticated Dataverse identity, including user, business unit and organization IDs. |
| `env logout -e dev` / `env logout --all` | Clear local sign-in state for the target or all profiles. Retain configuration. |
| `env remove dev` | Confirm unless `--yes`/`-y` was given. Remove only this profile and its cached authentication state. Clear its global selection without choosing a replacement. Preserve external credentials, certificates, environment variables, repository bindings and other profiles. No `remove --all`. |
| `env export dev -o dev.json` / `env export --all -o environments.json` | Export configuration and unresolved references only. Exclude credentials, tokens and caches. |
| `env import environments.json` | Accept a single profile or collection. Reject name conflicts unless `--force` explicitly permits replacement. Import and export preserve global selection. |
| `env refresh` | Invalidate metadata for the resolved environment across participating processes, separately from authentication state. |

With the planned `env add --test` or `env update --test`, test the candidate in isolation before saving. A failed test must leave saved configuration unchanged. Selection is independent of authentication.

[2B.2D M2](phase-2b-2d-auth-design.md#m2-implementation) implements immutable identity, selection, explicit login, confirmed removal and silent `env test <name>`. `env test --url` supports isolated application drafts with the existing credential prefix; delegated drafts have no saved session. The table includes future commands and authentication options; see the [CLI README](../../src/XrmTools.Cli/README.md) for available syntax and [upgrade behavior](../../src/XrmTools.Cli/README.md#upgrading-an-existing-profile-directory). `env edit` remains a future enhancement.

### Authentication

```shell
xrmtools env add dev --url <url>
xrmtools env add app --url <url> --auth client-secret --client-id "{env:DEV_CLIENT_ID}" --tenant-id "{env:DEV_TENANT_ID}" --client-secret "{env:DEV_SECRET}"
xrmtools env add cert --url <url> --auth certificate --client-id <guid> --tenant-id <guid> --certificate ./app.pfx --certificate-password "{cred:DevCertificate:password}"
xrmtools env add ci --url <url> --auth federated --client-id <guid> --tenant-id <guid> --token-file ./federated-token
xrmtools env add host --url <url> --auth managed-identity --test
```

- `interactive` is the default authentication mode. Certificate authentication supports files and Windows certificate-store paths.
- Use explicit options in place of `--credentials <prefix>`. Sensitive values accept references exclusively. Non-sensitive authentication parameters accept literals or references. Preserve references verbatim and resolve at runtime. Support `{env:NAME}` and Windows `{cred:NAME:password}` consistently with the VSIX.
- Invalidate affected token leases and metadata on target or resolved identity changes, including changes to referenced tenant or client IDs. Preserve [authentication revision guarantees](phase-1g.md). Routine renewal for the same identity keeps caches warm.
- Managed identity uses the host's system-assigned identity by default. `--client-id` selects a user-assigned identity. Fail explicitly on unavailable hosts without switching authentication methods. Verify on a supported Azure host before release.

## Interaction and authorization

Prompt only when interactive. Redirected stdin disables prompts. Authentication UI opens only from explicit sign-in commands such as `env login`; ordinary commands renew silently and fail with a login suggestion when interaction is required. There is no `--non-interactive` flag ([2B.2D decision D2](phase-2b-2d-auth-design.md#approved-decisions)). Report missing inputs together and fail when required approval is unavailable.

| Option | Scope |
| --- | --- |
| `--yes`, `-y` | Accept eligible confirmations. Does not grant exceptional permissions. |
| `--force` | Override a documented command-specific restriction, such as import conflicts. |
| `--allow-delete` | Explicitly authorize implicit destructive cleanup. |
| `--allow-env-mismatch` | Authorize a write outside the repository target in unattended execution. |

Apply independent safeguards together. Neither redirected input nor a configuration file grants destructive authorization.

## Query inputs and parameters

```shell
xrmtools sql run contacts.xsql
xrmtools fetchxml run contacts.fetchxml --params-file parameters.json -p city=Brussels
xrmtools odata run requests.odata
xrmtools sql run -q "SELECT TOP 10 fullname FROM contact"
```

```powershell
Get-Content contacts.xsql -Raw | xrmtools sql run -
```

Choose exactly one input source per invocation. Use a positional file path, `--query` / `-q` for inline text, or positional `-` for stdin. Apply the same convention to `validate`, `explain` and `translate` where supported. Preserve language-specific parameter syntax and native query projections.

- Repeat `--param name=value` / `-p`. `--params-file` accepts a JSON object with typed values including null. Command-line values override file values.
- Match parameter names case-insensitively. Reject duplicates within each source, including JSON keys differing only by case.
- Use query context and Dataverse metadata for typing. Preserve `00123` for a text field and interpret `0` numerically for an option set. Support explicit typing when context is ambiguous.
- Prompt for missing required parameters when interactive. Report all missing names together otherwise.

## Results, formats and paging

| Selector | Behavior |
| --- | --- |
| `--format`, `-f` | Explicit format always wins. No `--json` alias. |
| `--output`, `-o` | Write results to a file. Infer format from extension when possible. |
| Interactive stdout | Human-readable table or formatted details by default. |
| Piped or redirected stdout | JSON by default. |

Offer `table`, `json`, `ndjson`, `csv`, `markdown` and `xml` where meaningful. Keep progress, warnings and diagnostics on stderr. Stream large results with bounded memory. JSON uses a direct object for one resource and an array for a collection. With `--include-meta`, wrap the same value in `data` and add operation-specific `meta`.

```json
{
  "data": [{"fullname": "Marie Dupont"}],
  "meta": {
    "environment": "dev",
    "count": 1,
    "hasMore": true,
    "continuationToken": "opaque-token",
    "durationMs": 183,
    "pageSize": 1
  }
}
```

- Business-data queries default to 5,000 results. Metadata discovery has no default result cap.
- Explicit native limits such as SQL `TOP` or FetchXML `top` replace the default where supported. `--limit <n>` sets a total cap and may further restrict a native limit. `--all` removes the CLI cap while respecting native query constraints.
- `--page-size <n>` controls HTTP page size independently. Default to the platform's page size. Retrieve subsequent pages as needed where supported.
- Never silently truncate. Indicate remaining results on stderr or in the requested envelope. Support `--continue <token>` for resumable queries. Keep paging details out of direct result data.

## Metadata discovery

```shell
xrmtools table list --solution CustomerManagement --custom
xrmtools column list contact -s address --select logicalName,attributeType --orderby "attributeType,logicalName desc"
xrmtools relationship list contact
xrmtools key list account
xrmtools optionset get contact.statuscode
xrmtools message get Create
xrmtools customapi get crln_GetRiskCategory
xrmtools solution get CustomerManagement
xrmtools operation list --type action --bound-to contact
xrmtools operation list --unbound
xrmtools operation get contact.crln_GetRiskCategory --expand parameters
```

Use `table`, `column`, `relationship`, `key`, `optionset`, `message`, `customapi`, `solution` and `operation`. `message` covers SDK messages and plugin processing. `customapi` covers Custom API definitions. `operation` covers Web API actions and functions. An unqualified operation lookup returns all matching signatures. Qualification narrows the binding. Keep a signatures collection even for one match. Invocation must resolve a specific signature.

### Search, order and projection

- `list` returns compact summaries. `get` returns detailed properties without related collections by default. Use Dataverse property names in canonical camelCase, for example `logicalName`, `attributeType` and `isCustomAttribute`.
- `--search` / `-s` matches case-insensitive substrings in logical names, schema names and localized display names. Combine filters such as `--custom`, `--solution` and `--type` with AND. Use dedicated filters initially.
- `--orderby` accepts comma-separated properties with optional `asc` or `desc`. Default to ascending logical name where applicable. Sort server-side when supported, otherwise locally. Filter and order before limiting. Permit ordering on fields omitted from output.
- `--select` and `--orderby` resolve property names case-insensitively. `--select` controls output. Retrieve only required fields, including those needed for filters and ordering.
- `--expand columns,relationships,keys` includes named collections. `--expand all` includes all supported related collections for that resource. Examples include `options` for choice columns and `parameters` for operations. Include operation return details with `--expand all`.
- Allow one nested level in `--select`. A qualified property implies expansion. For example, `table get contact --select logicalName,columns.logicalName,columns.attributeType` requests only those fields. Defer deeper paths. These options apply to metadata discovery, not query text.
- `--language <lcid>` selects a localized label. Default to the authenticated user's language and fall back to the organization base language when missing. `--language all` retains scalar properties and adds translation maps keyed by LCID, such as `displayNameTranslations`. Apply to names, descriptions and option labels. Restrict fetched translations where supported.

## Errors and exit status

Human-readable errors go to stderr. JSON and NDJSON modes emit a structured error as the final stderr line. Use stable machine codes, actionable suggestions and, where available, safe provider codes, correlation IDs, retry delays and source locations. Redact sensitive details. Set `retryable` only when the whole command can safely be repeated without intervention, not merely because the cause is transient.

Once a command has resolved an environment, `outcome` reports what it did to Dataverse: `notDispatched` (no request was sent), `responded` (every request sent was answered) or `unknown` (a request may have reached Dataverse without an answer). Treat `unknown` as possibly applied and check its effect before repeating a write; the CLI never sets `retryable` for it.

```json
{
  "error": {
    "code": "metadata.table_not_found",
    "message": "Table 'contcat' was not found.",
    "suggestions": ["contact"],
    "retryable": false
  }
}
```

| Exit | Meaning |
| ---: | --- |
| 0 | Success |
| 1 | Unexpected error or local I/O failure |
| 2 | Invalid arguments, configuration or syntax |
| 3 | Authentication failure |
| 4 | Authorization failure |
| 5 | Resource not found |
| 6 | Semantic validation failure |
| 7 | Dataverse or remote service failure |
| 8 | Network failure or timeout |
| 9 | Assertion failure |
| 10 | Operation conflict |
| 130 | User cancellation, including cancelled sign-in or Ctrl+C |

For queries, local syntax, structure and argument failures exit 2. Metadata binding failures and recognized Dataverse query validation errors exit 6. An unrecognized HTTP 400 remains a service failure (7); HTTP 404 remains not found (5) unless the service specifically reports a disabled organization. The implemented error fields, codes and sign-in reasons are listed in the [CLI README](../../src/XrmTools.Cli/README.md#output-and-errors) and [2B.2D M1](phase-2b-2d-auth-design.md#m1-implementation).

## Implementation handoff

Begin Phase 2B with command definitions, help and schema discovery, format and error handling, then profile management and repository resolution. Keep query, metadata and future development commands independently testable. Use the existing [Runtime metadata API](phase-1h.md) and [field-based projections](phase-1h-1.md). Measure startup, allocations and HTTP counts against equivalent Release workloads.

### Acceptance scenarios

1. Bind dev, select test globally and set `XRMTOOLS_ENV=test`. Implicit reads still target dev. An explicit test read succeeds without changing selection. An unattended write to test without mismatch authorization fails before sending the write.
2. With two profiles matching the bound URL and neither selected, unattended resolution reports both names. An explicit matching profile resolves without an environment warning.
3. Import and re-export a profile with unresolved references. Verify no resolved values or authentication state appear. A failed tested update preserves the original profile.
4. Pipe JSON results into a parser with diagnostics enabled. Verify the direct value equals the envelope's `data` for the same fixture. A missing resource returns code 5 and structured stderr.
5. Filter and order metadata by omitted properties. Verify only selected properties appear. Exercise a nested column projection and verify HTTP calls do not grow per column.
6. Exercise a paged result larger than 5,000 rows. Verify notice of truncation, continuation without gaps or duplicates and bounded-memory export.

### Open decisions

- Define explicit parameter type syntax and its interaction with OData document and sidecar variables.
- Specify profile export schema and nested repository binding discovery. Keep internal IDs local, independent of display names and repository URLs.
- Define continuation token scope, handling of partial streaming failures, unknown file extensions and format-specific restrictions on `--include-meta`.
- Decide whether any destructive commands require an explicit `-e` even when bound. Bind the actor before sensitive work; do not add privilege-based authentication prompts.

### Deferred

Keep `env edit` on the [roadmap](roadmap.md) as a future interactive front end to `env update`. Defer per-operation `--refresh` and persistent metadata caching. Specify trace, generation, registration, deployment and MCP commands in their respective milestones.

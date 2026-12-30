# Xrm Tools CLI independence

Working branch `feature/cli-v3` • Baseline `dca07a5` • [First Copilot task](../../.github/prompts/cli-v3-start.prompt.md)

The goal is to complete a Dataverse development cycle with Visual Studio closed. Visual Studio remains the primary UX. A developer or agent should be able to inspect a schema, generate checked-in code, build, review registration changes, deploy with authorization, run assertions and diagnose failures by correlation ID.

## Architecture

Keep one executable and a small set of cohesive libraries. Introduce projects as real code moves. The names and release number are proposals.

| Component | Owns |
| --- | --- |
| XrmTools.Cli | Composition, CLI binding, formatting, persistent backend, LSP and local MCP transports |
| XrmTools.Connections | Existing profiles, credentials, authentication and Dataverse connectivity |
| XrmTools.Runtime | Metadata, query and language semantics, tracing and reusable Dataverse operations |
| XrmTools.CodeGeneration (proposed) | Project-aware analysis, generation models, Scriban/native rendering and physical artifact coordination |
| XrmTools.Development (future) | Registration and deployment as those features move |
| VSIX | Editor/project events, dialogs, commands, navigation, project system and visual feedback |

CodeGeneration and Development depend on Runtime, which uses Connections. Compose generation lazily and verify that Roslyn, MSBuild and Scriban stay off the ordinary query startup path. Introduce assemblies as real code moves; the proposed generation boundary and dependency alternatives are in the [G0 design](code-generation-design.md).

CLI, backend, LSP and MCP adapters invoke typed services directly. Services accept explicit inputs and cancellation and return data, diagnostics or streams. Keep prompts, console output and VS objects in adapters. Preserve the warm VS backend and standard LSP framing.

## Compatibility and performance

Drop backward compatibility for pre-release public command syntax. Choose one consistent vocabulary. Add shortcuts only for usability. Update callers, help, tests and examples together. The Phase 0 inventory describes history and imposes no permanent compatibility requirement.

Working assumption for private IPC: ship and test a matched VSIX and backend. Allow breaking changes when they simplify the design or improve performance. Update both ends and packaging together. Detect incompatible versions at startup and give an actionable error. Avoid parallel protocol implementations unless a supported deployment needs them. Preserve user data, profiles and generated source independently of interface changes.

Performance is a release criterion. Compare equivalent Release builds on the same fixtures. Measure cold process startup separately from warm planning, first-page latency, allocations and metadata requests. Explain variance and resolve reproducible regressions before expanding the migration. Prefer direct typed calls and avoid redundant parsing, metadata fetches and serialization.

Start with [Phase 1A](../../.github/prompts/cli-v3-sql-planning.prompt.md).

The CLI project currently links SQL and OData sources from Core and execution and export files from the VSIX. Track ownership per feature. Move one consumer at a time behind a tested boundary before removing links. Avoid forcing the .NET Framework extension to load modern backend assemblies.

## Public CLI contract

[Phase 2A](phase-2a.md) records the agreed target syntax, environment safeguards, output and discovery rules, acceptance scenarios and open decisions. It supersedes the earlier candidate examples. See the [baseline](contract-baseline.md) for historical behavior.

## Environment profile editing

- [ ] **Initial CLI release** — Implement `xrmtools env update <profile>` for partial updates. Preserve unspecified settings, remove incompatible settings when authentication changes and invalidate affected sessions when the target or identity changes. With `--test`, verify the proposed configuration before saving. A failed update must leave the saved profile intact.
- [ ] **Future improvement** — Add `xrmtools env edit <profile>` as an interactive terminal editor after `env update` ships. Show the current configuration with credential references only, prompt for changes and let the user review or cancel before saving. Reuse the same validation, optional connectivity test, save and invalidation logic as `env update`. In non-interactive mode, direct callers to `env update` without changing the profile.

## Environment profile portability

- [ ] **Initial CLI release** — Support `xrmtools env export dev -o dev.json` and `xrmtools env export --all -o environments.json`. Export configuration and unresolved credential references only. Never include secret values, access tokens or authentication caches.
- [ ] **Initial CLI release** — Support `xrmtools env import <file>` for a single profile or a collection. Reject profile name conflicts unless the caller explicitly supplies `--force` to replace matching profiles. Neither import nor export changes the current profile selection.

## Profile removal and logout

- [ ] **Initial CLI release** — Require confirmation for `xrmtools env remove <profile>` unless `--yes` or `-y` is supplied. If confirmation is unavailable, fail without changes. Remove only the named local profile and its cached authentication state. Preserve other profiles, externally managed credentials, certificates, environment variables and repository bindings. If the removed profile was globally selected, clear that selection without choosing a replacement.
- [ ] **Initial CLI release** — Support `xrmtools env logout --all` to clear cached sign-in state across profiles while retaining their configuration. Omit `env remove --all`.

## Delivery sequence and acceptance criteria

| Phase | Deliverable | Evidence to advance |
| --- | --- | --- |
| 0 | Inventory commands, private methods and VS callers. Add characterization tests and measure startup. | Current behavior and proposed changes are recorded separately. |
| 1 | Extract shared SQL planning, then migrate remaining services incrementally. | Equivalent plans on common fixtures, matched VSIX/backend integration, LSP smoke tests and before/after performance evidence. |
| 2A | Document the public CLI contract. | Agreed behavior and open questions are recorded separately. |
| 2B | Implement command infrastructure and environment management. | Verify machine discovery, error contracts, profile portability, repository binding and write safeguards. |
| 2 (remaining) | Expose tables, columns, keys, relationships, choices, messages and solutions. Add search, projection, snapshots and refresh. Complete query execution. | From a terminal, discover a schema, validate and stream queries, then run a chained OData document with a failing assertion and observe a failing exit code. |
| 3 | Move trace filtering, correlation, detail, watch and temporary logging policies. | Find failed executions and demonstrate lease recovery after process interruption. Document what restores logging if no client restarts. |
| 4 | Migrate project-aware physical generation and introduce offline verification. | Equivalent outputs compile in classic and SDK projects without CLI or Dataverse. Explicit/opt-in verification detects stale artifacts; see [G0 design](code-generation-design.md). |
| 5 | Migrate plugin assemblies, packages and Custom APIs together. | A second plan after successful application is empty. Detect remote drift, removals and partial failure. |
| 6 | Move web resource manifest comparison and deployment. Share scaffolding and orchestrate PAC where useful. | A project can be created and deployed without VS. |
| 7 | Publish agent guidance and curated local MCP tools using the same operations. | Run a development scenario through CLI and MCP. Test denied actions as well as successful calls. |
| 8 | Dedicated app registration, platform testing, local and global .NET tools, standalone packages and signing. | Test clean install, pinned tool restore, upgrade and VSIX fallback. |

Capture generation and registration fixtures early. Measure cold CLI startup, warm backend latency, memory, metadata calls and large result streaming throughout. Record test environment and baseline before setting budgets.

## Decisions that protect workflow reliability

### Queries and metadata

Share cache logic across consumers. Scope cached data to organization, environment, identity and language. Test isolation, expiration and explicit refresh. Support files, stdin and inline queries where meaningful. Stream tabular results as JSON, NDJSON, CSV or Markdown. Preserve SQL explanation and FetchXML translation. Preserve OData request selection, sidecar variables, captures, chaining, guards, assertions and non-tabular HTTP responses.

### Generation

Keep generated source in Git by default; clean checkouts compile without connectivity or an installed CLI. VS uses supported document/project events and its warm backend. Retire Single-File Generators through migration; SDK projects do not require per-file Custom Tools. CLI project and individual-input generation use the same shared backend, with verification and later optional watch mode. New projects enable generation by default; existing projects explicitly opt in.

Coordinate shared global option sets and multiple outputs project-wide. Preserve template behavior and support nullable modes and all existing generator families; use Roslyn for semantic source analysis while retaining existing compiler-hosted attribute generators and analyzers. Separate models from Scriban rendering. Template and remote metadata changes require explicit regeneration; do not build elaborate include tracking. Metadata snapshots are optional and must not be required alongside committed source.

An offline CLI verification can report missing, edited or semantically stale artifacts, but a tool-free build cannot guarantee semantic freshness. Automatic generation never starts interactive authentication. Ownership, optional build verification, migration safeguards and remaining decisions are detailed in the [G0 design](code-generation-design.md).

### Registration

Extract decisions from PluginRegistrationService and IPluginRegistrationUI. Inspect artifacts without running plugin code. Compare desired state with Dataverse, preserve IDs and validate prefixes, API shapes, steps and images. Present additions, updates and removals separately. Bind reviewed plans to the artifact, organization, solution and relevant remote state. Revalidate before applying. Require explicit destructive authorization. Preserve phased API message refresh, report partial success and verify final state before retrying.

### Agents

Make direct CLI use reliable first. Expose a small local MCP surface with explicit environment and workspace scope. Separate metadata access, business data, traces, file writes and deployment permissions. Enforce policy at execution, including chained requests, actions and batches. Reject ambiguous operations under read-only access. Keep credentials and secure configuration out of plans and responses. Defer remote hosting.

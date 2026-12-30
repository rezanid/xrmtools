# Phase 2B.2D — Authentication recovery, diagnostics and user experience

**Status: approved with decisions D1–D8 ([below](#approved-decisions)).** M1–M5 are implemented; see [M5 implementation](#m5-implementation) for current verification results. Evidence for the original investigation: public tag `vsix/2.10.0.231` (`dca07a5`, also the roadmap baseline) and `feature/cli-v3` at `61c8125`. The incident analysis and line references below describe those pre-M1 sources, not an installed VSIX reproduction. The provider event that triggered the incident is unknown. The implementation reports use offline fixtures and the existing read-only app-only suite.

**Recommendation:** keep ordinary sends silent. Give each top-level operation an explicit target and intent. Let the host coordinate one recovery when interaction is actually required. Bind the identity before the first remote dependency of a sensitive operation, not just before its first write. Do not put a login-and-retry loop in the HTTP client.

The most important distinction in this incident is that **the working OData editor can sign in from a different process**. Merely enabling a boolean in Explorer or fixing the VSIX `GetPrincipalAsync` helper would leave other routes inconsistent. The other distinction is between **permission to sign in** and **permission to execute or repeat work**. Neither implies the other.

Decisions are collected [at the end](#approved-decisions). Apart from the M1 error contract, the recovery, diagnostic and wire names below are illustrative, not shipped contracts.

## Evidence and baseline

The [roadmap](roadmap.md) calls for one lazy host, a warm backend, matched private protocols, independent CLI use and no VS dependency in Runtime. [Phase 2A](phase-2a.md) is the target, not a description of every current command. [Phase 1F](phase-1f-review.md#confirmed-correctness-gap-identity-isolation), [1G](phase-1g.md), [1H](phase-1h.md) and [1H.1](phase-1h-1.md#authentication-and-lifetime) explain why a current URL, a current principal and a current metadata session are different things. Do not back-project 1G/1H onto the release.

[2B.1](phase-2b-1.md) introduced offline discovery; [2B.2](phase-2b-2.md) implemented structured output and exits; [2B.2A](phase-2b-2a.md) supersedes the earlier full-build limitation and provides package verification. [2B.2B](phase-2b-2b.md) measured app-only reads, **not** user interaction, WAM or an installed VSIX. [2B.2C](phase-2b-2c-design.md) provides fixture and lifecycle context; provisioning credentials and a privileged sandbox are not an authentication test strategy. The [baseline](contract-baseline.md) is historical, not a compatibility requirement.

Source notation below: `V/` = [src/XrmTools](../../src/XrmTools), `C/` = [src/XrmTools.Cli/Cli](../../src/XrmTools.Cli/Cli), `A/` = [src/XrmTools.Cli/Connections](../../src/XrmTools.Cli/Connections), `R/` = [src/XrmTools.Cli/Runtime](../../src/XrmTools.Cli/Runtime). Line numbers refer to `61c8125` unless marked **release**. VSIX paths in the incident are unchanged between these commits except for unrelated relationship type names in `ExplorerDataService`. The backend and Connections did change.

### What explains the reported exception

1. **The message has a precise origin.** On the release, a missing/unusable delegated cache, missing remembered broker account, ambiguous account set or `MsalUiRequiredException` can produce `SignInRequiredException` (`A/Authentication.cs:127–166`, **release**; also `A/TenantDiscoveringAuthentication.cs`, `GetTokenLeaseAsync`, if there is no remembered tenant). `C/BackendServer.cs:151–155` **release** maps that exception to `signInRequired` / “Sign in to this environment and retry.” `V/Environments/CliBackendClient.cs:34–43,147–180` turns the error event into `CliBackendException`. This is not a diagnosis of why Entra required interaction. In particular, the text is not proof of access-token expiration, revocation or HTTP 403.
2. **Explorer has two silent paths.** `V/Commands/RefreshDataverseExplorerCommand.cs:28` → `DataverseExplorer/Views/DataverseExplorerWindow.cs:92–95` → `ViewModels/DataverseExplorerViewModel.cs:150–152,250–283` (tree mode). `Services/ExplorerCategoryProviders.cs:44–66` creates packages, assemblies and tables. Packages/assemblies use `ExplorerDataService.cs:49–55,84–99` → `V/WebApi/Methods/RetrieveMultiple.cs:30,45` → `WebApiService.cs:38–57,85–97` → select with `false`, send with `false` → `http.send`. Tables, children and solutions use `ExplorerTableMetadataClient.cs:20–42` → `V/WebApi/CliWebApiTransport.cs:73–80,105–117` → `explorer.*` **without** the connection helper. Both ultimately acquire a lease; neither asks for interaction. See `C/BackendServer.cs:227–228,320–339,373` and `C/ExplorerTableMetadataReader.cs:36,109,144` **release**. This bypasses recovery policy, not bearer authentication.
3. **Repeated reporting is possible even without concurrency.** Refresh awaits each root in sequence; `LoadNodeCoreAsync` catches, marks the node, logs and returns, so the next root still runs (`DataverseExplorerViewModel.cs:274–337`). Assemblies and tables already log and rethrow in `ExplorerDataService.cs:95–99,188–192`; children have similar catches at 150–154 and 230–234. This gives both multiple attempts and multiple logs for one attempt. The exact count of visible errors in the incident is not established. `InitializeAsync` and the environment-change handler also call `RefreshAsync` (238–250); treating every refresh as a click would create a second defect.
4. **Registration's interactive check is too late.** `V/Commands/RegisterPluginCommand.cs:118` → `V/Services/PluginRegistrationService.cs:194–249`. A package with solution information can read the publisher prefix at 234, 658–701; the catch at 687 warns and continues, including on an auth exception. The WebApi-category validator is local model validation (`V/Validation/WebApiPluginAssemblyValidator.cs:17–90`). The existing-assembly query at 262 uses the same silent web service. On failure, 317–321 logs and **returns failure**; `GetActiveEnvironmentAsync(true)` at 330 is never reached. Even removal review at 290 precedes that check. This applies to plugins and their Custom APIs. Project unregistration likewise looks up the assembly at 100 before delegating at 105 to the overload that checks at 125. The target overload alone is not evidence that the whole flow is protected.
5. **WhoAmI works because it is an explicit OData run, not because WhoAmI is special.** `V/OData/ODataResponseMargin.cs:49,127,345–445` uses `ODataRemoteExecution.cs:31–72`, passing a WAM/browser choice and owner to `xrmtools/odata/startRun`. `C/OData/ODataLanguageServer.Execution.cs:23–24` → `ODataExecutionSession.cs:21–26,49–64` → source-linked `V/OData/ODataExecutionService.cs:177–206` (see `C/XrmTools.Cli.csproj:44–52`). The run injects `C/CliComposition.cs:146–158` **release** (now 159–180): try lease, catch sign-in-required when a method was supplied, sign in, possibly fall back to browser, then read the principal and send with that expectation. The similarly named VSIX constructor at `ODataExecutionService.cs:160–163` is **not** the active margin's login path. Guards can skip the request before authentication.
6. **Why other features can recover:** the OData server and backend have separate in-memory sessions but normally share the saved profile, data directory, tenant hint and per-profile delegated MSAL storage. With matching settings and no usable backend lease, the next silent acquisition can see the OData login. The release's `C/BackendConnections.cs:16–46` has a process cache and 401 eviction, not 1G's shared revision. This explanation fits the observation; it is not evidence that all existing leases were immediately invalidated, or that the same account was selected.

```mermaid
sequenceDiagram
    participant V as VSIX
    participant B as Warm backend
    participant S as Shared sign-in storage
    participant L as OData server
    participant D as Dataverse
    loop Explorer roots or early registration read
        V->>B: http.send or explorer.tables
        B->>S: Silent acquisition
        S-->>B: No usable delegated session
        B-->>V: signInRequired
    end
    V->>L: Explicit GET WhoAmI run with sign-in method
    L->>S: Silent acquisition, then interactive MSAL if required
    S-->>L: Saved account and usable lease
    L->>D: GET WhoAmI as selected principal
    D-->>L: Identity
    V->>B: Later refresh
    B->>S: Silent acquisition now succeeds
    B->>D: Read
```

This diagram shows the reported missing-session case, not a universal 401 flow. A raw `http.send` returns HTTP status/headers to the VSIX after dispatch. Other readers can turn an actual 401 into the same *exception type* as a pre-send miss. Do not infer dispatch state from that type or a translated message.

### Current mechanics on the branch

| Boundary | Verified behavior and remaining gap |
| --- | --- |
| Selection and compatibility | `V/Environments/DataverseEnvironmentProvider.cs:28–58,60–103` reads the catalog for selection; global uses name, solution/project and user scopes use the first normalized URL match. `true` also reads a principal with a default cancellation token, then discards it. Selection is written **before** authentication; notification is in `finally`. `C/BackendServer.cs:194–197,431–437` also has first-URL resolution and an optional URL guard. No identity is implied by the URL. |
| VSIX connection | `V/Environments/CliDataverseConnection.cs:28–81` attempts `auth.identity`, then on `signInRequired` takes a case-insensitive name semaphore, tries identity again, gets an HWND, calls `auth.signIn`, retries browser on `wamUnavailable`, and reads identity again. `SendAsync` retries transport only with interaction allowed and no expected principal; the returned principal is not applied to the retry. A semaphore serializes attempts, not their failed/cancelled results. It does not coordinate OData or draft tests. |
| Host composition | `C/CliComposition.cs:14–56,61–155,200–250` lazily builds per-process HTTP, profiles, revisions and `BackendConnections` for the backend, query paths and each LSP. Saved `env whoami` instead uses `DataverseClient` directly; delegated acquisition is revision-wrapped, but this does not give the whole HTTP call the backend's guards. App WhoAmI goes directly to the app provider. Hosted processes strip client/tenant overrides and configure VS proxy settings (`V/Environments/CliBackendClient.cs:110–118`); a standalone process can resolve different settings. |
| Delegated and app providers | `A/Authentication.cs:56–128,133–191,193–226` uses explicit browser or WAM account selection, or device code; silent uses remembered WAM ID or exactly one cached user, not an arbitrary account. The user principal contains tenant and home account ID, not a display name. `A/TenantDiscoveringAuthentication.cs:16–51,113–121` remembers the tenant after login. `A/MsalAppTokenProvider.cs:20–56` uses `/.default` with secret, certificate or federated assertion and an app tenant/client principal. `C/AppCredentialConfiguration.cs:7–49` resolves IDs at creation and credential material at acquisition, including VS user-variable fallback. No interactive fallback for apps. |
| Warm lease and HTTP | `C/BackendConnections.cs:24–110` serializes acquisition per immutable profile, verifies the saved profile once per revision, reuses leases with more than two minutes remaining, and rejects unstable revisions/unknown principals with revisions enabled. A changed **previously known** principal advances the revision. `A/DataverseWebApi.cs:16–45` checks target, token and optional expected principal before `readyToSend` and HTTP. Backend checks revision around readiness and after headers, evicts only the matching token on 401 and returns the response. No automatic HTTP replay. Clearing the lease also loses its previous-principal comparison; MSAL can still return a rejected cached token. Neither effect proves an identity change occurred. |
| Cross-process lifetime | `A/AuthenticationRevisionStore.cs:117–206,263–271`, `RevisionedEnvironmentAuthentication.cs:11–36`, `ProfileStore.cs:194–222`: per-name mapped even/stable and odd/mutating counter with exclusive writer, expected-version check, abandoned-change recovery and conservative invalidation even on cancellation. Saved sign-in/out surround the mutation; mere selection does not advance it. `ProfileCatalog.Revision` is a **different**, catalog-wide optimistic concurrency GUID. Profile deletion/rename changes revisions but is not MSAL cache cleanup (`ProfileStore.cs:36–78`; CLI README:136–141). Recreating the same cache key could rediscover old sign-in state. |
| Metadata and publication | `C/BackendConnections.cs:16–19`, `R/Metadata/DataverseMetadataSession.cs:367–400,420–468`: public sessions pin a stable revision and first principal; check cache, send and parse boundaries. `C/EditorEnvironment.cs:16–70` plus each server's request checks and 500 ms monitor guard editor results. `C/CliComposition.cs:123–140` also constructs an internal session for CSDL/alternate keys without the public connection's explicit revision; outer LSP checks and revision-aware sender still matter. `C/ExplorerTableMetadataReader.cs:17–41,111–139` combines metadata with separate forms/views sends, and follows pages without a common expected principal. Per-send checks are not an operation-wide pin. |

### Consumer matrix

“Silent” means the route does not request UI, not that it cannot fail. “Explicit” means a verified gesture at the command boundary, **not** a visible window, focus, active document, or any call to a method named `Refresh`.

| Consumer and source | Today | Target policy |
| --- | --- | --- |
| Explorer open, environment change, registration notifications, tree restore (`V/DataverseExplorer/ViewModels/DataverseExplorerViewModel.cs:201–250,388–445`) | Shared refresh or subtree reload, silent, category-level failures | Background. Stop dependent loads on shared auth failure; one tree status; preserve ordinary independent category errors. |
| Toolbar refresh, filter/solution picker, node refresh/expand, collection discovery (`Views/DataverseExplorerWindowControl.xaml.cs:195–198,301–306,348`; `ViewModels/ExplorerCollectionSession.cs:102–129`) | Two transports above; `Expanded` can also be programmatic; workspace refresh may load a collection | Explicit click/key or command can recover once; automatic path restoration, filter recomputation and delayed events inherit origin, not fresh consent. Retry only current, read-only work. |
| Explorer SQL/FetchXML/OData templates, Custom API client/OpenAPI and collections (`V/DataverseExplorer/Services/TableSqlCommandProvider.cs:50`, `CustomApiOpenApiCollectionOperation.cs:24–34,78–83`; `C/BackendServer.cs:232–234`) | `sql.template` formats local inputs; other templates can use loaded nodes. Collection and API generation query the service and compare URLs | No login for local formatting. Explicit generation may recover before required metadata; recheck node, inputs and destination before publishing. |
| Plugin assembly/package, steps, images, Custom API registration and unregister | Early reads and late preflight above. Batches, second lookup, API creation, message refresh and dependent steps (`V/Services/PluginRegistrationService.cs:396–469,584–650`) | Explicit bound plan/apply. Include both unregister overloads and Explorer targets. Never replay as a unit. |
| Web resources (`V/Services/WebResourceRegistrationService.cs:78,159–167,292`) | Interactive selection then ordinary web service, including batch and file-related requests | Same binding across lookup, upload, batch and publish; surface partial results. |
| Plugin vs entity custom tools (`V/CodeGen/PluginCodeGenerator.cs:143–155,372`; `EntityCodeGenerator.cs:140–151,296`) | Plugin permits UI, entity does not. Both fetch metadata. SDK message lookup can log and return null on any error (`V/Xrm/Repositories/SdkMessageRepository.cs:210–230`) | Unknown/automatic invocation silent. Explicit Xrm Tools generation can recover. Propagate auth as unavailable, never as missing schema. |
| SQL/FetchXML custom tools (`V/Sql/SqlCodeGenerator.cs:31–58`; `FetchXml/CodeGen/FetchXmlCodeGenerator.cs:91,117`, `FetchXmlParser.cs:12–73`) | `.xsql` uses `PrepareCodeAsync` → `sql.plan`; other SQL compilation and FetchXML parsing here are local. SQL deliberately replaces stale callable output on failure | No network for local-only work. Preserve fail-closed generator semantics; no automatic file rewrites on sign-in. Offer explicit regenerate. |
| C# completion, refactorings, suggested actions, assembly picker, Custom API source/client generation (`V/CodeCompletion/XrmCompletionSourceBase.cs:35–158`, `Xrm/CodeCompletion/XrmPluginDefCompletionSource.cs:182–189`, `CodeRefactoringProviders/WebApiServiceHelper.cs:13–32`, `UI/AssemblySelectionViewModel.cs:118–147`, `CodeGen/CustomApi/CustomApiSourceGenerator.cs:43–54`, `CustomApiOpenApiGenerator.cs:31–81`) | Repository or direct Web API. Some completion paths return empty for missing credentials, configuration and sign-in alike. URL checks and per-run dictionaries do not bind an account | Discovery/preview silent; user invocation can recover if metadata is needed. No background sign-in, no stale edit or generator output. |
| VS SQL execute, explain, code plan and result pages (`V/Sql/SqlEditor.cs:52,121–133`, `WebApi/CliWebApiTransport.cs:82–103`; `C/BackendServer.cs:235–265,293–318`) | Direct `sql.plan`, then `sql.page` via FetchXML reader, no helper policy or cross-page principal | Explicit run/plan, silent automatic use. Parse first. Return binding with plan and require it for pages; never mix rows. |
| VS FetchXML (`V/FetchXml/FetchXmlQueryService.cs:21–42`) | Select `false`, entity-set lookup and batch send `false`; checks outer and reads inner response | Explicit run can recover. Bind entity-set resolution through final page. A batch POST is not automatically replayable. |
| VS OData single/document, captures, guards, assertions (`V/OData/ODataExecutionService.cs:177–226`, `ODataExecutionCoordinator.cs:131–248`) | Separate interactive route above; principal checked for referenced captures, per-request sends, not one identity commitment for all unrelated rows | VS owns consent. Pre-bind at first actionable request; no interaction on open, inspection or skipped requests. Preserve guard order, stop chain on failure; no implicit rerun. |
| SQL, FetchXML and OData LSP metadata (`C/Sql/SqlLanguageServer.cs:214–249,288–293,515–555`; `FetchXml/FetchXmlLanguageServer.cs:13–22,173–178,363–391`; `OData/ODataLanguageServer.cs:399–410`) | Silent. Shared cache pattern; OData CSDL has a one-time `window/showMessage` warning, SQL/Fetch generally degrade to partial/empty results. Not a unified actionable signal | One scoped state transition to client; retain offline syntax and unaffected results. Revalidate current documents after stable recovery. |
| Trace query, detail, logging and timed restoration (`V/PluginTrace/TraceExplorerViewModel.cs:122–149,173–207`; `TraceLoggingViewModel.cs:80–90`; `TraceExplorerService.cs:38–45,100–121`; `TraceLoggingLeaseManager.cs:159–164`) | Poll silent, manual query/detail interactive. Initialization/change can load logging via default `interactive=true`. Lease restore intentionally silent and can target a non-selected environment | Automatic loads/polls silent. Explicit changes bound writes. Restore only the recorded target, organization, identity and policy; if unprovable, retain recovery notice/lease, not an unsolicited login or redirected PATCH. |
| Select/manage, saved test and reset (`V/Commands/SelectEnvironmentCommand.cs:83`, `ManageEnvironmentsCommand.cs:91–119`, `UI/EnvironmentSelectorViewModel.cs:136–154`, `EnvironmentEditorViewModel.cs:217–262,305–309`) | Selection can initiate login. Selector tests WhoAmI with `true` and `CancellationToken.None`, formats exceptions. Editor's “Reset” signs out by saved or entered name | Selection alone is local. Named saved actions use cancellable binding, independent of current selection. No reset by a draft name. |
| Draft editor and migration (`V/Environments/CliEnvironmentProfiles.cs:87–132,141–163,185–223`; `C/CliComposition.cs:233–254`) | Migration/import and save are catalog paths. Editor test passes method, repeats WAM fallback; delegated test uses isolated temporary auth and signs in even if an equivalent saved session exists. App test uses app provider | Preserve isolated drafts and temporary credential cleanup. Route unchanged saved tests through silent saved path. No implicit migration login. |
| Solution and PCF PAC commands (`V/DataverseSolutions/PacAuthBridge.cs:44–131`, `DataverseSolutionCommandService.cs:353–385`, `DataverseSolutionProjectCreationService.cs:149–164`, `PcfProjectService.cs:115–140`) | Separate PAC profile store and confirmations; first matching URL can win. Reauthentication/retry wrappers exist; PCF rechecks selection | Keep PAC separate. Do not equate Xrm login to PAC identity. Disambiguate profiles and require evidence before retry; no automatic repeat of import/push/side effects from text matching. |
| Public `env` (`C/EnvironmentCommands.cs:20–74,111–166,190–200`) | Add saves before optional login and selects on success; test is a named **draft** with required URL; login explicit; logout user-only; whoami silent. List/use/rename/remove local. Explicit name/`--env` or global, not full 2A resolution | Explicit credential actions only; separate saved/draft test, logout scope and selection. Offline catalog/discovery stays offline. |
| Public queries and transports (`C/CliComposition.cs:43–57`, `Sql/SqlCommands.cs:36–92`, `FetchXml/FetchXmlRunCommand.cs:25–43`) | SQL validate/explain/translate/run and FetchXML run are silent; validation can be offline. `odata lsp`, not a public OData runner. `backend serve` and LSP are protocol hosts | Default no incidental CLI login; optional terminal recovery below. Same safety for future OData/development/MCP. |
| Backend (`C/BackendServer.cs:192–339`) | `profiles.*`, `auth.identity/signIn/signOut`, `http.send`, `sql.*`, `explorer.*` have separate shapes. `profiles.test` can initiate UI. `hello` reports 1 | Only explicit auth and approved isolated-draft operations may invoke a provider UI. Typed reads and raw transport share binding and failures, not a common JSON-over-HTTP wrapper. |

### Gaps to close, not evidence of incidents

- **URL-only caches and stale results.** `V/Xrm/Repositories/XrmRepository.cs:27–47,72–79` scopes asynchronous process-wide cache entries by current base URL, fetched separately from the data. `SdkMessageRepository.cs:104–118,146–150` and `SolutionRepository.cs:25–29` use this. `V/WebApi/WebApiService.cs:28–65` keys elastic-table consistency tokens by name/URL, not identity (these are **not** access tokens). A same-URL account switch or selection change during a fetch can invalidate those assumptions. The old `XrmSchemaProvider*.cs` files are not the basis of this finding; the VSIX project's explicit compile list matters.
- **Auth loss is not consistently visible.** `C/OData/ODataMetadataCache.cs:26–39,54–75` distinguishes `SignInRequiredException` and `HttpRequestException` 401 from generic connection errors. Generic failure can retain a previous value (failed loads have a 15 s freshness window, positives 10 min). A typed `DataverseResponseException` 401 can take the latter path. Do not serve an old projection on loss of authorization merely because the revision has not changed.
- **Different checks at different times.** Selection, profile equality, principal and revision can each change separately. An absolute URL guard prevents some retargeting, not a same-URL account swap. VSIX repository calls re-read selection, and paging, captures, upload and response consumption can outlive a header check. `C/BackendConnections.cs:47–73,100–108` compares renewal to `session.Token`; clearing it on rejection removes that comparison point. Prior external changes, first acquisition in another process and authorization changes are not solved by a counter alone.
- **Extra work.** A failed generic send can incur two more silent identity calls before login plus one after, followed by another send. Explorer roots can repeat the failure. `GetBaseUrlAsync`/selection may repeatedly read `profiles.list`; the first Runtime miss can access the lease twice (pin and send), normally a cheap second **cache hit**, not two Entra calls. `V/CodeCompletion/XrmCompletionSourceBase.cs:64–65` can request both matching names and a catalog. Do not equate method counts to network counts.

## Proposed architecture

### One operation, one target, one host interaction policy

| Owner | Responsibility | Explicitly outside it |
| --- | --- | --- |
| Connections | Saved/draft profile semantics, references, tenant discovery, MSAL/cache/broker mechanics, revision store, lease, typed provider/HTTP facts and guarded send. Move reusable lease/binding behavior here as real callers converge, reusing `BackendConnections` logic. | No VS, prompts, terminal detection, output strings as control flow or business retry policy. |
| Runtime and later Development | Accept bound connection/sender and cancellation. Preserve 1H session/projection invariants. Classify operation semantics and report stage, dispatch and partial progress. | No HWND, MSAL exception parsing, host selection, approval dialogs or new authentication service. |
| CLI composition / backend | Resolve immutable effective target, own warm connections, verify binding and operation phase, expose typed protocol results. Standalone CLI calls the same services **in process**. | No arbitrary `allowInteraction` on sends or metadata. No terminal formatting on protocol stdout. |
| VSIX | One shared coordinator in existing MEF composition (evolve `CliDataverseConnection`), intent, confirmation, UI owner, cancellation, status, action routing and safe resumption. Commands own retry boundaries. | No MSAL copy, credential ferry, global HTTP retry handler or blocking shell callback. |
| Language servers | Silent metadata and execution, bounded negative caching, current-document checks and state notifications. Client offers actions. | No browser, broker prompt or device flow decided by an LSP request. |
| Other hosts | CLI interaction only through explicit sign-in commands (D2); future MCP owns workspace/permission scope and user handoff. | Never infer approval from an agent, input file, tool argument, environment binding or authentication success. |

No new assembly, agent daemon, distributed lock service, persistent metadata store or mandatory session registry. Keep the .NET Framework VSIX on wire data; do not load modern Runtime into it. Prefer a small immutable operation context and typed failure detail over another provider hierarchy. Retire the interaction boolean at callers as each slice migrates. Separate selection from authentication.

**Capture before asynchronous work:** operation ID and origin (`background`, `user`, `signIn`, `switchAccount`, `test`), operation kind/effects, selection generation and source, immutable profile ID and normalized HTTPS root, optional organization pin, non-secret effective auth configuration version, expected identity if known, document/tree/artifact version and cancellation. Use the profile's own generation, not the catalog GUID for all leases. A saved action on an explicitly named non-current profile is bound to that profile; it must not silently become an action on the current one.

**Bind at first need:** for a single ordinary read, piggyback the binding on the real operation; do not issue `auth.identity` first. For multi-call reads return the binding on the first response and require it thereafter. For a write, sensitive chain or multi-phase plan, silently prepare once after local validation but before remote dependencies. The backend verifies profile, URL, stable revision, resolved authority/client, known principal and any required organization ID. Return an opaque, process-scoped comparison value plus a safe display hint when available, never a bearer credential. A binding is an expectation, not authority: recompute and compare on every send. Discard on backend restart. Keep raw account IDs inside the connection boundary where possible.

**OData across processes:** on an ordinary unbound read, let the OData server establish its own silent binding. No backend preflight. When the backend has already established the actor (recovery or sensitive review), require equality before dispatch in the OData process. Use the shared profile revision and a deterministic, non-secret comparison stamp over the resolved profile scope and principal, computed by Connections in both processes. Compare the epoch separately: a successful login advances it even for the same actor. Verify any prior actor expectation first, then issue a fresh binding for the new epoch. Pass the stamp only in private execution requests/results; it is pseudonymous, not a credential or log field. Do not pass a backend-local handle as though another process could verify it. Ordinary LSP notifications carry neither stamp nor principal nor shared revision. A simpler alternative is to let the OData server own the entire silent binding and require a fresh user run and review after VS sign-in for sensitive work. Never exchange access tokens.

**Selection and profile redesign:** implement one resolver with Phase 2A precedence: explicit `-e/--env` (or visible VS session override), nearest applicable `xrmtools.json` up to repository root, `XRMTOOLS_ENV`, global selection. Named profile management targets the named profile. Invalid configured sources fail without fallback. Resolve URLs by normalized root, sole match or matching global selection as specified; otherwise request a choice or return candidates to a trusted caller. Never take the first match. Keep personal names and credentials out of bindings. Show source, effective profile and full root, and persistently flag an override. Map existing solution/project settings visibly during migration; do not silently convert them into repository files or global defaults.

Verify a configured organization pin before relying on a URL; reuse verified Dataverse organization evidence for the same binding within the operation, otherwise use WhoAmI once. An Entra tenant ID is not a Dataverse organization ID, and an account hint is not an authenticated Dataverse user ID. Never accept a different organization at a pinned URL, even with mismatch authorization. For an intentional override compare the **two** targets and apply the separate mismatch rule. Another profile for the same organization is not a target mismatch, but a change of actor invalidates an approval. Per D4 there are no privilege-based prompts; destructive confirmations are a separate policy. Re-evaluate binding/configuration before apply, not just at toolbar render.

Treat the saved structured profile as authoritative, not a round-trip through a connection string. `V/Environments/CliEnvironmentProfiles.cs:23–49,165–214` projects a subset into `DataverseEnvironment`, preserves the original for unchanged settings, expands some IDs and can write a literal secret to Credential Manager while creating a draft. `C/AppCredentialConfiguration.cs:7–16` also resolves IDs early. Preserve references and unsupported fields losslessly; an editor unable to represent a method must show it read-only or require an explicit conversion, never silently downgrade it to delegated login. Stage credential changes with the candidate and clean up newly owned temporary entries on failure. Never delete a pre-existing external reference. These are profile-lifecycle requirements, not reasons to rewrite all profiles during recovery.

### States and transitions

Keep selection, credential state, operation outcome and authorization separate. “Ready” means a usable lease was observed under this binding, **not** that every action is authorized. Toolbar state is last known, not a polling service.

| Observation | Transition / outcome | Host action |
| --- | --- | --- |
| No target, ambiguous URL, changed config or missing pin evidence | Unresolved / verification required | Select, edit or verify; no speculative login. |
| New selection, process restart or stale observation | Unknown → silent acquisition on demand | No login or WhoAmI to paint UI. |
| Valid stable cached lease | Ready → ready | Return immediately. |
| Expiring/expired lease | Renewing → ready for same principal | Normal MSAL silent refresh, no forced refresh, revision change or metadata flush. |
| Missing delegated session, consent/MFA required, recoverable invalid grant | Sign-in required → awaiting host decision → signing in | One eligible gesture may confirm. Recognize revocation only on reliable provider evidence; otherwise do not guess. |
| Explicit logout | Signed out | Clear local state and dependent views; do not silently reselect a broker account. User action required. |
| User cancels or declines | End gesture as cancelled; retain signed-out/required or re-evaluate after mutation | No error stack, browser fallback or queued reprompt. A later deliberate gesture can retry. |
| Stable success after sign-in | Verify actual principal and target → ready; changed/unknown expectation → conflict | New session, not resurrection of old work. With no prior identity show and bind the selected actor before sensitive review. |
| Revision odd, stale binding or changed principal | Changing / superseded → unknown at next stable revision | Invalidate old work; never relabel old data. Recovery of an abandoned writer is not proof of login. |
| Remote 401 | Rejected lease → bounded silent reacquisition or classified failure | Not by itself evidence of UI requirement. Preserve status and outcome. |
| 403, disabled org, blocked policy, invalid grant not resolvable by user | Denied/blocked for relevant resource or scope | Explain permission, admin or policy remedy; no login loop or indiscriminate logout. |
| Missing app material, invalid profile, locked storage | Credential/configuration action required | Repair reference, configuration or secure store, not user login. |
| DNS, timeout, throttle, temporary provider/service failure | Temporarily unavailable | Keep identity separate, respect retry delay; no new login. |

### Interaction concurrency and invalidation

1. Issue a **gesture ID** at the UI command boundary. Propagate it to nested calls, retries, node loads and all registration phases. Programmatic callbacks have no new gesture. Give one gesture at most one recovery budget. Record terminal cancellation/failure on the gesture through completion of all children; do not reset it merely because a semaphore released or the revision advanced.
2. Share one in-flight **result task**, not just a lock, by data scope, profile key, normalized root, auth configuration, expected identity (or explicit unbound state) and starting stable epoch. Do not merge saved with draft, different expectations, different profiles on one URL, switch-account with ordinary recovery, or incompatible owner actions. Serialize conflicting mutations per profile. A caller arriving during the flight's own odd revision observes that flight, not a new prompt. Background callers never elect a leader or grant interaction.
3. Elect and register synchronously under a short lock; run continuations asynchronously outside it. Register interested gestures **before** their parallel work. On cancellation/decline, complete all enrolled waiters with the same terminal result. Retain a per-key completed-at gesture sequence watermark for already-started late arrivals, including siblings returning from other transports after cancellation. A higher sequence from an actual later command can retry immediately; no permanent negative latch or arbitrary UI cooldown. Prune once older gestures drain. Bound/scope failure backoff for background work separately.
4. Only the leader rechecks current selection/configuration and silent state if another flight or process could have fixed it. Use one confirmation, never hold a metadata, editor dispatcher, IPC output, profile-store or token lock while awaiting VS UI. Switch with JTF for owner/dialog and presentation only. Serialize modal presentation per VS owner if necessary, **not** unrelated silent work. Async waiters cancel independently; cancel shared interaction when no interested users remain, on target invalidation, owner closure or package shutdown. Do not strand a detached waiter or let one cancellation cancel another user's operation.
5. After consent, backend starts an **expected-revision** 1G mutation. Compare under the writer lock, not just before queueing. Keep the existing exclusive mutation over actual provider cache changes/interactive flow, not the preceding confirmation. If the epoch moved, do not launch another UI: re-evaluate silently after stability and reject an incompatible result. Keep catalog and revision lock ordering consistent; never reacquire the profile-writer lock from within a revision writer. Avoid holding the ordinary lease gate while waiting for modal interaction; readers seeing an odd epoch fail fast or await the flight outside locks. Preserve existing secure cache locking and cancellation cleanup.
6. On success, cancellation or failure, observe the new stable revision; verify target generation, actual principal, organization pin, inputs and remaining effect budget before continuation. If the environment switches A → B → A during UI, the original generation is still obsolete. Request cancellation; provider UI may complete anyway. Do not select A again, publish its result into B, clear B's caches or assume cancellation undid a provider cache write. A different account is a new operation, not recovery of the old one.
7. Keep the 1G mapped reads, request-time checks, 500 ms language-server monitoring and crash recovery. In VS, use the existing backend channel for a coalesced invalidation notification for observed profiles (or a bounded long poll that does not occupy a normal request slot). Compare mapped counters **in the backend**, not via timer-driven `auth.identity` IPC. Notify “invalidate” on change/instability, not “signed in”. On disconnect mark unknown and discard bindings. Check on actual use as well. Competing VS instances/CLI invocations share invalidation and writer exclusion, **not** a distributed modal result; expected-revision checks prevent queued duplicate provider launches. No promise to suppress simultaneous confirmations in independent hosts.

Key VSIX repository/cache entries by bound profile, organization, principal stamp, auth epoch, language and projection as applicable. Reject old results after parsing and before publication; drop session tokens, dependent captures, pending plans, stale Explorer/trace nodes and negative auth entries on invalidation. If a VSIX cache cannot verify freshness cheaply, remove that cache or move that read behind the revision-aware backend rather than making an IPC call on every completion. Preserve unaffected caches. `env refresh` needs a distinct metadata generation, not a fake authentication mutation.

For future referenced tenant/client IDs, compare resolved **non-secret** identity inputs at resolution, renewal and sensitive boundaries. Invalidate on change under the shared protocol before leasing for a new identity. Do not resolve secrets per keystroke. Environment variables can differ by process and may require host restart; fail a mismatched stamp rather than letting two configurations share a binding. Separate remembered principal from disposable token so 401 eviction cannot erase identity-change detection. Per D6, key the MSAL cache partition, WAM account marker, tenant hint and revision by an immutable profile ID, not the display name, so rename and cosmetic edits preserve authentication without copying a secure cache. Identity-related edits (URL, tenant, client or method) and removal retire the profile's cache associations and advance its revision; do not delete external credentials or other profiles. A removed and recreated profile gets a new ID, so it cannot rediscover old sign-in state.

Limits remain those of [1G](phase-1g.md#boundaries-and-limitations): cooperating versions and home, stable mapping directory, platform locking restrictions, external edits and permission changes not instantly visible, final check vs delivery race, and no recall of dispatched HTTP. Do not claim atomicity across provider UI, files and Dataverse.

```mermaid
sequenceDiagram
    actor U as Developer
    participant V as VS coordinator
    participant B as Backend
    participant P as Connections and MSAL
    participant D as Dataverse
    U->>V: Refresh Explorer
    V->>B: First read, captured target
    B->>P: Cached lease or silent acquisition
    P-->>B: Interaction required
    B-->>V: Typed challenge, not dispatched
    Note over V: Stop sibling loads. Join matching gestures.
    V->>U: Environment, URL, account, operation
    alt Cancel
        U-->>V: Cancel
        V-->>U: One actionable tree status
    else Sign in
        U-->>V: Sign in
        V->>B: Explicit login, expected epoch and owner
        B->>P: Guarded mutation, verify resulting lease
        P-->>B: Stable new identity evidence
        B-->>V: Binding or conflict
        opt Same target, eligible identity and current tree
            V->>B: Fresh bound read, recovery budget spent
            B->>D: Load requested roots
            D-->>V: Publish through backend after freshness checks
        end
    end
```

```mermaid
sequenceDiagram
    participant E as Editor
    participant L as Language server
    participant V as VS coordinator
    participant B as Backend or standalone CLI
    participant R as Shared revision
    E->>L: Completion or diagnostics
    L->>R: Check current epoch
    L->>L: Silent metadata miss requires login
    L-->>E: Offline result and scoped state change
    E->>V: Show Sign in action, no provider UI
    alt User selects Sign in
        V->>B: Explicit login without second confirmation
    else External terminal login
        Note over B: No editor interaction needed
    end
    B->>R: Odd during mutation, then new even value
    L->>R: Request check or existing monitor
    L->>L: Discard stale work, reload only demanded metadata
    L-->>E: Revalidate current document, clear notice on success
```

### Dispatch and operation safety

Track **each request** and an aggregate **effect ledger** for the operation. This is not a durable transaction system. Keep the last confirmed phase, completed/failed/unknown subrequests, whether output was consumed, and whether any remote or local effect may have begun. A pre-send failure on step three does not undo steps one and two.

| Evidence | Recovery rule |
| --- | --- |
| `notDispatched`: authoritative failure before the HTTP handoff and before consuming a non-rewindable input | May acquire and construct the first request once, under the same verified intent and binding. Do not reuse a sent `HttpRequestMessage`. If there were prior effects, do not restart the operation. |
| `dispatched` or `unknown`: HTTP handoff started, upload invited/consumed without stronger proof, timeout, cancellation, IPC loss or process exit | Assume possible effects. No automatic write retry. Report uncertainty even when the user cancelled; reconcile remote state before any new apply. Missing events are not proof of non-dispatch. |
| `responded`: HTTP or batch result known | Classify status and individual parts, including mixed/failed changesets. Preserve confirmed successes. Never infer that a 401, 403 or failed outer envelope permits repeating writes. |
| `partial`: earlier writes, emitted rows, captures, files or dependent actions | Stop. Report progress and next safe action. Never restart a stream, append duplicate rows, blindly resume a chain or publish a stale file. |

`C/BackendServer.cs:343–379` creates the upload pipe before authentication but announces/connects it via `readyToSend`; `A/DataverseWebApi.cs:23–36` checks lease/principal first. Mark handoff conservatively **before** `HttpClient.SendAsync`. A failure before an upload event can be certified by the backend, not guessed by the client. Preserve cancellation, request IDs, streaming and terminal errors after headers. A missing dispatch field defaults to unknown.

For a proven side-effect-free, reconstructible read with no published output, allow **one** total automatic reissue, not one per layer. On 401 evict just the used lease, coalesce renewal and use an appropriate cache-bypassing silent acquisition once where supported (MSAL [WithForceRefresh](https://learn.microsoft.com/en-us/dotnet/api/microsoft.identity.client.acquiretokensilentparameterbuilder.withforcerefresh), verify pinned package and broker behavior). Keep a newer lease installed by another request. If renewal needs UI, apply host policy before that single reissue. If still rejected, stop with the real code. No generic replay of arbitrary OData, actions/functions of unknown effect, `$batch`, uploads, PAC commands or writes. Re-authentication may prepare **future** work without repeating the failed work.

**Registration sequence:** snapshot target and artifact → parse/build and validate locally → acquire and bind before publisher, existing assembly, solution, SDK or validation reads requiring the network → fetch and plan with bound repositories → present environment, organization, actor, additions, updates, removals and required approvals → revalidate binding, artifact and drift → apply guarded phases. Reuse the bound sender for every relative request, lookup, upload and batch part; never re-read ambient selection as the destination. On pre-write invalidation discard the plan and approvals. On later failure stop, reconcile assembly/package, API definitions, refreshed messages and steps/images, then present a new diff. Authentication cannot approve deletion or a repository mismatch. Preserve existing IDs and dependencies.

```mermaid
sequenceDiagram
    actor U as Developer
    participant V as Registration
    participant B as Bound sender
    participant D as Dataverse
    U->>V: Register validated artifact
    V->>B: Prepare target and principal, recover before reads
    B-->>V: Verified binding
    V->>D: Bound discovery via sender
    V->>U: Review target, actor and changes
    U-->>V: Approve this plan
    V->>B: Recheck and apply phase one
    B->>D: Assembly or package batch
    D-->>B: Confirmed result
    B-->>V: Record completed phase
    V->>B: Apply next phase with original binding
    alt Changed before handoff
        B-->>V: Conflict, next phase not dispatched
    else Response lost after handoff
        B->>D: Custom API changes
        B-->>V: Unknown outcome
    end
    V-->>U: Stop, show progress and require reconciliation
```

## Visual Studio experience

### Revised UX decisions (approved with M4A)

These decisions refine D5 and supersede conflicting placement details below:

- **Keep the existing toolbar environment combo** as it is. The selection not staying in sync is a known defect, fixed in M4B. Do not add adjacent status text, dynamic toolbar icons or a second toolbar selector.
- **Add a reusable WPF environment picker to Dataverse Explorer** in M4B, above the existing solution picker. It shows the environment, its full URL and authentication status, and exposes the per-environment actions (Sign in, Switch account, Manage environments).
- **Keep the existing environment editor** (Manage Environments) as the only UI for configuring profiles. Recovery actions open it; they do not duplicate its fields.
- **Use native Visual Studio InfoBars at the top of the tool window** for actionable background authentication notices (`IVsInfoBarHost`/`IVsInfoBarUIFactory`, as the existing InfoBars do). Editors use the same native InfoBars on their frame.
- **Use only supported extensibility.** No visual-tree manipulation, restyling of shell chrome or dynamic toolbar icon tricks.

The toolbar status and actions described in the first bullet below are therefore replaced by the Explorer picker and InfoBars. The confirmation, Explorer, editor and action rules still apply.

**Reuse the toolbar, do not add a second selector.** `V/VSCommandTable.vsct:64–112,348–355` already defines `XrmToolsToolbar`, `XrmToolsToolbarGroup`, a 120-pixel `DropDownCombo` with `DynamicVisibility`/`DefaultInvisible`, a list command and a separate Explorer toolbar. `V/XrmToolsPackage.cs:253–257` initializes both dropdown handlers. `V/Commands/ManageEnvironmentsCommand.cs:48–120,131–190` returns the cached current value and a synchronous array of strings via COM `OutValue`; the list listens for environment changes, the current display refreshes on its own actions. It is not a rich per-row WPF surface.

The project targets .NET Framework 4.8, Toolkit 17 and the VS 17.14 SDK (`V/XrmTools.csproj:23,840–855`, `source.extension.vsixmanifest:15–20`). Microsoft's [Combo element](https://learn.microsoft.com/en-us/visualstudio/extensibility/combo-element?view=vs-2022) documents a non-editable package-filled dropdown and `idCommandList`; [toolbar guidance](https://learn.microsoft.com/en-us/visualstudio/extensibility/adding-a-toolbar?view=vs-2022) documents docking, customization and persisted user placement. The existing toolbar declares an item-context parent (`IDM_VS_CTXT_ITEMNODE`, line 83), unlike the SDK's standalone example. Check actual placement and visibility on a clean and a customized profile before changing flags. These are supported building blocks, not proof of installed visibility or exact rendering.

- Make the existing selector available consistently when the package is active, preserving the user's ability to hide/move it. Show unique profile names, bound to immutable IDs in the snapshot. Move “Manage environments…” out of the string list into adjacent commands to avoid collisions. Add a compact adjacent command with dynamic text such as **Sign in required**, **Signed in**, **Application**, **Checking…**, **Unknown** or **Override** and an actions menu. Status must not be parsed back into a profile name. Show full URL, source, actor hint, last verified status and override details in the accessible action surface; do not depend on width, color, a tooltip or permanent visibility. Mirror actions in Explorer and Manage Environments.
- For a missing, removed or ambiguous environment, use one non-modal notice across VS entry points: **Create environment**, **Select existing environment**, **Dismiss**. Do not choose another profile or start login. Dismiss leaves the target unresolved. Re-resolve after a choice; never resume an old write under the replacement target.
- Share an immutable display snapshot updated on selection, catalog, auth and binding changes. Synchronously return it from combo/status callbacks; schedule any refresh asynchronously, coalesce, then request command UI refresh on the UI thread. No IPC, token lookup, `.Wait()`, `.Result` or new JTF synchronous bridge in these callbacks. Prototype width, text refresh, visibility flags, overflow and command routing in the experimental instance before committing to placement.
- **Confirmation example** using the existing themed `Microsoft.VisualStudio.PlatformUI.DialogWindow` pattern (`V/UI/EnvironmentEditorDialog.xaml.cs:11`, `EnvironmentEditor.cs:33–42`, `EnvironmentSelectorDialog.xaml.cs:18–38`), not a generic Yes/No box:

  > **Sign in to continue?**\
  > Operation: Register plug-ins and Custom APIs\
  > Environment: Contoso Development (profile: Dev)\
  > Organization: <https://contoso-dev.crm4.dynamics.com/>\
  > Account: Alex (last used; verify after sign-in)\
  > Signing in does not deploy changes. You will review them first.\
  > **Sign in** · **Cancel**

  Use the full validated root, not a connection string. Use a trusted local account hint only when known; otherwise “Account not known”. Do not derive a user-facing email from an opaque principal. Escape/close means Cancel; default to the safe action, restore focus, close confirmation before showing provider UI. One confirmation may explain a configured browser fallback for genuine broker unavailability, not for denial, user cancellation or a generic MSAL failure. Never bypass an explicitly required broker policy.
- **Explorer:** replace repeated error nodes with “Sign in to Dev to load Dataverse Explorer. [Sign in] [Manage environments]”. Keep a persistent target mismatch warning. Distinguish a mouse/keyboard expansion from programmatic expansion (instrument command/input origins; a routed `Expanded` alone is insufficient). After successful login reload only visible current roots/expanded branches once; discard obsolete solution filters and selections when scope changes.
- **Editors:** “Dataverse suggestions for Dev are paused. [Sign in] [Choose environment]”. Reuse `InfoBarModel` and hyperlinks as in `V/UI/InfoBars/FoundNewEnvironmentInfoBar.cs:23–67` and `NugetUpdateInfoBar.cs:21–62`, but scope to the affected frame via [IVsInfoBarHost / VSFPROPID_InfoBarHost](https://learn.microsoft.com/en-us/dotnet/api/microsoft.visualstudio.shell.interop.ivsinfobarhost?view=visualstudiosdk-2022) and [IVsInfoBarUIFactory.CreateInfoBar](https://learn.microsoft.com/en-us/dotnet/api/microsoft.visualstudio.shell.interop.ivsinfobaruifactory.createinfobar?view=visualstudiosdk-2022). One per frame/profile; unadvise and close on disposal, recovery or retarget. Dismissal suppresses that observation, not the toolbar action. If the host is absent, use Explorer/toolbar and a single scoped non-modal notice, not a global dialog per document.
- **Generators:** `V/CodeGen/BaseCodeGeneratorWithSiteAsync.cs:122–173` has a synchronous JTF bridge and an async callback; neither signature proves the trigger. Default both to silent unless a dedicated Xrm Tools command supplies trusted user intent. Offer **Sign in and regenerate** from an explicit action, re-reading the current buffer and confirming the intended outputs. No modal inside the synchronous bridge. Do not reinterpret SQL's error placeholder as successful generation.
- **Accessibility/localization:** use VS theme resources and image monikers, text equivalents and automation names, keyboard access keys, predictable tab order, screen-reader status announcements only on transitions, DPI-aware wrapping for full URLs, high contrast and RTL tests. Use `Resources/Strings.resx`, appropriate VSCT resources and localized sentence templates, not concatenated provider strings. Treat names as text, never markup or commands.

| Action | Behavior |
| --- | --- |
| Sign in | Explicit toolbar, tree, InfoBar or saved-profile action already showing target: no extra confirmation. Resolve expected target and initiate named delegated flow. When the action is stale, refresh rather than sign in elsewhere. |
| Sign out | Replace ambiguous “Reset sign-in” for saved users. End local profile sign-in only; clear dependent state across processes. Explain that Windows/Entra sessions and PAC are unaffected. For apps offer **Clear cached session**, not an account sign-out or deletion of credentials. |
| Switch account | Explicit account picker even if a lease is valid. No logout-first requirement. Invalidate prior results/approvals, verify the resulting identity. Cancellation may have touched storage; re-evaluate, do not promise rollback. Hide for app profiles. |
| Test connection | Saved: silent first, confirm only if needed, then one WhoAmI and verify pin. Show verified organization/user and distinguish login from authorization. Draft: label temporary test clearly, isolate storage, never change saved selection/revision or promote credentials implicitly. App test never offers user login. |
| Switch environment | Local choice only. Display source and any override until cleared; cancel superseded work. Do not force login to browse settings. Explicit global selection and temporary repository override are distinct actions. |

## Diagnostics and host contracts

### Where information is lost today

| Evidence | Consequence |
| --- | --- |
| `A/Authentication.cs:106–128,170–182` collapses UI-required details, maps non-cancellation WAM MSAL exceptions to `WamSignInException`, and reduces other failures to generic text. `A/MsalAppTokenProvider.cs:51–56` groups MSAL, network, crypto and non-caller timeout. `A/TenantDiscoveringAuthentication.cs:91–94,120` uses `ConnectionException`. | Provider error code, classification, correlation and retry information can disappear before either host sees it. WAM fallback exists in three places and can mistake a real policy error for unavailable broker. |
| `C/EnvironmentCommands.cs:128–139` catches `ConnectionException` and replaces it with `AuthenticationFailureException`. `C/CliErrors.cs:37–44,60–68` generalizes again; missing reference details are reduced to “Check the configured credential reference.” | Login, WhoAmI and draft test can assign different codes/exits to discovery/storage failures. A locked cache can become generic remote failure; an app timeout can become non-retryable authentication failure. `Tests/CommandTests.cs:295–301` even asserts generic login text. |
| `A/DataverseClient.cs:25–36`, `C/FetchXml/FetchXmlQueryClient.cs:154–159` throw `SignInRequiredException` on HTTP 401. `C/EnvironmentCommands.cs:159–165` special-cases app rejection, whereas `C/Sql/SqlCommands.cs:89–92` and `C/FetchXml/FetchXmlRunCommand.cs:35–38` use generic auth failure. Draft app test can reach the generic delegated-login suggestion. | A post-send rejection loses status and request ID and can be confused with a pre-send challenge. `auth.rejected_app`, `auth.failed` and `auth.sign_in_required` are not interchangeable. |
| `R/Metadata/DataverseMetadataSession.cs:23,34,49,157,202,328,362` mixes `EnsureSuccessStatusCode` and typed exceptions; `C/ExplorerTableMetadataReader.cs:30–32,119–121` uses generic `ConnectionException`. `A/EnvironmentProfile.cs:139–156` extracts GUIDs; `C/CliErrors.cs:44–58,87–101` handles selected codes and HTTP statuses. | Some paths retain only status, some only text. General `FromHttp` drops Dataverse code; human rendering omits structured IDs. Disabled-environment and aggregate-limit mappings are worth retaining. |
| `C/BackendServer.cs:153–175` forwards some exception messages, collapses `ConnectionException` to `connection` and HTTP/IO to `transport`. `V/Environments/CliBackendClient.cs:34–43,279–294` translates cancellation and credential references specially. | VS cannot reliably distinguish denial, remote failure, stale identity or timeout. `missingCredential` may be more actionable locally than CLI, but reference names need a disclosure policy. |
| [WebApi Extensions.cs:67–120](../../src/XrmTools.WebApi/Extensions.cs#L67) retains content and uses service messages/reason phrases. `V/WebApi/WebApiService.cs:72–81`, `PluginRegistrationService.cs:404–406`, `UI/EnvironmentSelectorViewModel.cs:148–150`, `OData/ODataExecutionCoordinator.cs:246–248` log or format exceptions/messages. | Risk of arbitrary remote text in diagnostics, duplicate stack traces and misleading cancellation. Retained response content is not proof it was logged. Deliberately requested OData response data is a separate UX surface, not diagnostic input. |

M1 addresses the CLI and Connections losses in the first four rows for the public command paths; see [M1 implementation](#m1-implementation). The private v1 protocol, remaining metadata readers and VSIX UX are later work.

**Phase 2A alignment.** `C/CliApplication.cs:7–10,69–75` decides output/machine errors, not interaction. `C/CliDefinitions.cs:50` makes `--env` valid (`-e` too); the issue was generic placeholders, quoting and inappropriate app guidance, not invalid syntax. `C/CliErrors.cs:16–25` has a closed schema: adding fields requires updating discovery, serialization and tests together. The pre-M1 README said missing material exited 2 (87) and auth/remote failure exited 1 (249–254), conflicting with 196–211 and actual exit 3 for missing app credentials. `Tests/ProcessTests.cs:98,160` and `CliOutputTests.cs:98–101` are useful baselines. [2B.2B contract observations](phase-2b-2b.md#contract-observations-not-changed) also flagged unused exit 6: separate local syntax (2) from proven semantic validation (6); do not recategorize every 400, missing environment or provider configuration failure as validation.

### Preserve facts once, render per host

Classify at the first boundary that knows the facts, before lossy wrapping. Extend existing typed connection failures and `CliError` rather than sharing CLI output objects with Runtime. Carry stable category/code, provider, stage, optional safe provider code/classification, status, service code, correlation/request IDs with provenance, bounded retry delay, remediation key and dispatch/effect evidence. Adapters map to local strings, suggestions and exits. Preserve an operation ID separate from provider IDs. Never decide recovery by substring matching.

| Evidence | Proposed stable code / CLI exit | Remediation and retry policy |
| --- | --- | --- |
| No delegated session / actionable MSAL UI requirement | `auth.sign_in_required` / 3 | Explicit sign-in for that profile, no autonomous retry. Use [MSAL classification](https://learn.microsoft.com/en-us/entra/msal/dotnet/advanced/exceptions/understanding-msaluirequiredexception) for consent, MFA, password or additional action. |
| Confirmed revoked user grant / user token rejected after recovery | `auth.grant_revoked` or `auth.token_rejected` / 3 | Reauthenticate if supported; persistent failure: check tenant, resource and admin policy. `invalid_grant` alone is not proof of revocation. |
| Missing reference, invalid/expired app credential, rejected app token | `auth.credential_missing`, `auth.credential_rejected`, `auth.rejected_app` / 3 | Identify safe reference **kind/field**, check configuration, rotation, tenant or application user; never suggest browser login. |
| Unavailable secure cache / required broker unavailable | `auth.storage_unavailable` / 3; `auth.method_unavailable` / 3 | Unlock store or choose a supported method. Unsupported argument/platform combination detected in parsing stays 2. |
| Malformed profile/URL/ID, no selection, ambiguous resolution | `env.invalid_configuration` or `env.ambiguous` / 2 | Fix selection/configuration. Named profile not found remains `env.profile_not_found` / 5. |
| Dataverse 403 / definitive policy denial | `dataverse.forbidden` or `auth.policy_denied` / 4 | Security role, admin approval or policy remedy. Distinguish an actionable user challenge from hard denial. |
| Provider/Dataverse throttle or outage, disabled org | `auth.provider_unavailable`, `dataverse.throttled`, `dataverse.failed`, `dataverse.environment_disabled` / 7 | Only transient failures eligible for bounded backoff. Disabled org is not a missing table or expired login. |
| Network/TLS/timeout including tenant discovery | `network.failed` or `network.timeout` / 8 | Connectivity/proxy guidance. Retry only when transient and operation-safe; do not weaken TLS. |
| Profile/identity/organization changed or replan required | `auth.binding_changed` or `env.organization_mismatch` / 10 | Stop, inspect target and replan. Unknown write outcome retains the cause/exit plus `outcome: unknown`, not a claim of rollback. |
| User declined, broker cancelled or Ctrl+C | `cli.cancelled` / 130 | One concise result; distinguish timeout, supersession and shutdown. No stack trace. |

Unknown failures stay sanitized (`cli.unexpected` / 1 for unexpected defects); retain Phase 2A exits 0, 5, 6 and 9 for their own meanings. `retryable` means safe for the **caller to repeat this operation without intervention**, not just that the cause is temporary. False for interaction, denial, streamed partial results, writes with possible effects or uncertainty. A separate cause/delay can explain transience.

Example M3 JSON/NDJSON **stderr** diagnostic (exit 3; no stdout before work). M1 ships every field except `stage` and `outcome`, which need M3 dispatch evidence:

```json
{"error":{"code":"auth.sign_in_required","message":"Sign-in is required for environment 'Dev West'.","suggestions":["Run 'xrmtools env login --env \"Dev West\"' and retry."],"retryable":false,"reason":"interactionRequired","stage":"acquire","outcome":"notDispatched","provider":"entra","providerCode":"invalid_grant","entraCodes":[50076],"correlationId":"11111111-2222-4333-8444-555555555555"}}
```

Use a closed allowlist: recognized MSAL `ErrorCode`, UI classification, structured numeric Entra codes when actually supplied, bounded recognized Dataverse hex codes, numeric status, parsed GUIDs from trusted fields/known headers (`x-ms-service-request-id`, `REQ_ID`, `x-ms-correlation-request-id`), bounded retry intervals. Do not scrape AADSTS numbers out of exception prose. Preserve distinct provider and service IDs when both exist; human output should include useful IDs for support. Read at most a bounded error envelope when necessary; never consume a success stream to classify it. Ignore malformed, unexpected or oversized fields. Build messages from local templates. No access/refresh tokens, claims challenges, device codes, secrets, assertion contents, connection strings, raw headers/bodies, full exceptions, inner messages, paths, account identifiers or credential values in diagnostics, telemetry or traces. Restrict named reference hints to validated local interactive settings; redact by default for machine/agent output.

Expected auth state transitions are status, not exceptions to log at every layer. One host-owned notice per affected scope and one terminal result per operation. Log unexpected defects once with sanitized context. Keep required device instructions in the expressly authorized private terminal interaction, never normal diagnostics, redirected streams or MCP. Preserve Phase 2B.2 stderr separation, nonzero exits, partial-stream rules and atomic file destinations; prefer exactly one structured failure line in machine mode.

### Matched backend and LSP changes

- Replace the private v1 shape when needed. `hello` exists (`C/BackendServer.cs:192`); `V/Environments/CliBackendClient.cs:24–31,46–81` does not negotiate it on the normal call path. Require one version/capability handshake on process startup, fail with a reinstall/update instruction on mismatch, and test both payload architectures. Do not add a handshake per operation or a permanent fallback protocol.
- Keep `profiles.list/use/save/...` offline. Replace first-match `resolveUrl` with the common resolver. Separate `profiles.testDraft` from saved `test` (verified WhoAmI). Replace loosely optional `auth.identity` with silent `auth.prepare` for pre-bound operations. `auth.signIn` explicitly receives expected target/epoch, method, purpose and optional owner from the host; return verified binding or conflict, eliminating the post-login identity IPC when possible. `auth.signOut` must verify the intended saved profile, not just a mutable name. Only explicit approved calls can initiate provider UI.
- `http.send`, `sql.plan/page` and `explorer.*` take or establish binding as appropriate. Return binding with initial results/headers, structured failure and dispatch evidence with terminal events. Preserve raw response semantics for inspection, including status and multipart parts; handle authentication failure before converting arbitrary bodies to exceptions. Never treat `headers` as complete success. Unknown/old peer, malformed evidence or broken pipe fails closed.
- Negotiate a private LSP capability for scoped **state changes** carrying selection generation and category, not sign-in instructions, secrets, principal or mapped counter. Clients discard stale generations. Coalesce across language clients in VS; standalone clients without it get at most a generic non-modal hint and continue offline. Do not turn auth errors into source squiggles.
- Remove provider method/HWND from OData `startRun`. Keep its session, accepted run IDs, cancellation and progress. Prefer a typed `needsAuthentication` stop **before first dispatch** on the actual execution path, so skipped guards and the warm path incur no extra VS call. VS authenticates via the backend; only a verified unchanged, eligible pre-dispatch run may be submitted afresh with a new ID and matching execution stamp. For a sensitive document require binding before the first effective row and review under that actor. If a row ran, stop with progress; do not restart or silently continue. On authorization or revision loss invalidate capture inspection/completion as well as execution.

### Standalone CLI, headless and future clients

Implemented in M2 (D2/D6): `env login` is explicit consent; `env add --login` requests that same action after saving. There are **no** `--interactive` or `--non-interactive` flags. Ordinary commands attempt silent acquisition and renewal whether or not a terminal is attached. A delegated challenge exits 3 with guidance for the resolved target. Draft testing must never borrow a saved session or apply changes to a saved profile. Output redirection is not an authentication policy. Do not add an interactive dependency to discovery, help, schema, offline parsing or local configuration inspection.

| Context | Rule |
| --- | --- |
| Human terminal | Run `env login --env <name>` (or `env add --login`). Prompts and device-code instructions go to the terminal's stderr, never stdout. Explicit `--method browser`, `wam` or `device-code` selects the method; reject unavailable methods clearly. No automatic device-code fallback. Every other command stays silent and names the login command to run. |
| CI, scripts, agents and redirected streams | Use ordinary commands with silent renewal and app profiles where possible. Never invoke `env login` or `env add --login` automatically. Use plain `env add` for unattended saves and `env remove <name> --yes` only with advance authorization. |
| Redirected output / JSON | Phase 2A output mode and interaction stay separate. Machine output never contains prompts, device codes or interaction state beyond the structured error. |
| App, certificate, federation, future managed identity | Resolve references at use. **Never fall back to delegated authentication.** Preserve `{env:...}` and `{cred:...}` references; validate without exporting values. Managed identity is a target design, not a current option; fail closed if unavailable, verify on supported Azure hosts later. |
| Future MCP/AI | Host enforces workspace, environment and capability policy and never invokes sign-in commands on the agent's behalf. Return safe structured failure and a human handoff, not executable login text as authority or a token tool. Re-resolve after human login; fresh authorization for writes. |

`--yes`/`-y`, `--force`, `--allow-delete` and `--allow-env-mismatch` remain independent; none grants login or substitutes for another. Preserve offline help and generated schemas. No pre-release syntax aliases needed. Profile lifecycle (D6): `env add` saves by default and signs in only with `--login`; it selects only the first profile automatically, and `--use` selects explicitly. A failed `--login` keeps the saved profile, reports “saved, not signed in” and does not undo or change that independent selection. `env remove` asks for confirmation unless `--yes`/`-y` is supplied, clears a removed selection without choosing another profile and cleans up dependent authentication state. Draft `env test` stays isolated from saved caches, revisions and selection. `env edit` remains a future enhancement: cosmetic edits will preserve authentication and identity-related edits will invalidate it. Implement `env logout --all` as per-profile local invalidation with partial-failure reporting, not external sign-out.

## Performance and verification

**Budgets first by counts, then by timings.** [2B.2B](phase-2b-2b.md#interpretation) observed about 185–200 ms per Dataverse round trip, a roughly 22 MB uncompressed CSDL and 8.5–9.1 s cold CSDL header waits in one environment. These are historical observations, not universal thresholds. [1H.1](phase-1h-1.md) provides same-fixture session and warm LSP baselines. A WhoAmI before every read or a global “refresh all metadata” after login would materially change the workload.

| Fixture | Acceptance invariant |
| --- | --- |
| Help, schema, invalid syntax, skipped guard, toolbar/status paint | Zero token-provider and Dataverse calls; no synchronous IPC on paint. |
| Warm completion / Runtime cache hit | No extra token acquisition, HTTP, metadata loads, file opens or round-trip to VS. Preserve mapped checks, projection coalescing and per-document guards. |
| Warm ordinary read and same-principal renewal | No extra preflight IPC/WhoAmI; one required read. One acquisition per concurrent renewal wave per process/profile, no metadata flush. Track short-lived leases separately. |
| Many cold roots, documents and requests; cancelled interaction | One host confirmation and one provider flow per compatible wave, zero on background; no repeated prompts or failure storms. Count silent attempts, metadata and UI separately, including after cancellation and external sign-in. |
| Binding and recovery | At most one additional prepare round trip per sensitive operation when not piggybacked; zero per subrequest. Count required pin verification separately. One bounded safe reissue, zero blind writes. |

Compare equivalent Release builds of this branch baseline and each slice, same fixtures, OS/architecture, runtime, proxy, language and cache conditions. Use existing metadata/session benchmarks, `LanguageServerIdentityPerformanceTests.MeasureWarmCompletion`, `ODataLanguageServerTests.MeasureLspSerialization` and 1G/1H.1 switches. Alternate baseline/candidate order after warmup; measure cold CLI/process launch separately from warm backend IPC, first page, delegated silent hit, renewal, failure, recovery excluding human dwell, and visible document revalidation. Record sample sizes, p50/p95, spread, allocations, retained state, UI-thread time, lock waits, request counts, bytes, mapping opens, callbacks and idle wakeups. Test one and many profiles, multiple VS clients and a real-scale synthetic CSDL. Instrument fake providers/handlers rather than infer calls from elapsed time. Reject unexplained recurring regressions or count increases; set numerical latency budgets after reproducible baselines. No new performance results are claimed here.

### Deterministic tests for implementation

Use controlled clocks, barriers, fake providers/HTTP, in-memory IPC, independent revision stores and disposable test homes; no desktop, real tokens or timing sleeps. Extend `src/XrmTools.Cli/Tests` (`AuthenticationRevisionTests`, `BackendTests`, `CommandTests`, `CliOutputTests`, `ProcessTests`, `AppTokenTests`, language-server and metadata tests) and `src/Tests/XrmTools.Tests` (Explorer, registration, Web API transport, trace, environment dropdown/editor and PAC tests).

1. Characterize the incident using one missing-session fake: record the first outgoing call for each Explorer root and package/assembly/unregistration; demonstrate failure before the old check and the separate OData path. After migration assert one actionable state, no early registration HTTP, no duplicate logs. Cover ordinary category errors and restoration that is not a gesture.
2. Script valid lease, expiry/same actor, 401 with an already refreshed lease, repeated 401, UI-required, revoked/ambiguous grant, broker unavailable vs cancellation/policy, locked cache, missing and invalid app material, discovery timeout, 403, 429 and 5xx. Assert actual acquisition/dispatch counts, exact codes, IDs, exit, retry flag and next action across equivalent paths.
3. Race 32 same-key consumers including a delayed sibling, mixed background/explicit, one/all waiter cancellation, pre-confirmation cancellation, broker cancellation, another deliberate click, two profiles at one URL, conflicting expected users, A → B → A, owner closure and shutdown. Check no stalled UI dispatcher, duplicate flow, cache bleed or retained tasks.
4. Cross-process tests: successful/failed/cancelled mutation, odd writer death, external logout during warm reads, changed referenced tenant/client, remove/recreate, rename, unchanged selection-only revision, stale results during parse/publish and same-actor renewal. Assert no shared revisions in LSP notifications, no stale capture preview or negative cache after success. Draft test must not change saved cache/revision.
5. Inject before lease, before/after upload invitation, before handoff, after headers, mid-body, between pages, after emitted rows and between registration phases. Include partial batch failures, lost completion, cancellation after dispatch, stale artifact and same-URL account switch. Assert zero duplicated writes/rows, correct uncertainty and invalidation of prior approvals.
6. Contract tests: closed JSON schema, stdout/stderr, malicious exception/header/body strings, unknown provider fields, newline/control characters and sentinel secrets across logs, VS errors, LSP, backend, CLI and MCP-shaped responses. Verify local hints vs machine redaction, human correlation IDs, configured invalid source, pinned mismatch, redirected input, machine output and conflicting flags.

### Integration and manual gates

- Exercise real packaged processes with fake endpoints/providers and isolated homes: backend handshake/version rejection, cancellation while a prompt is pending, named pipes, LSP framing and all three clients, VSIX x64/ARM64 payloads and package inspection per 2B.2A. Run non-friend Runtime API tests. Verify no VS types in Runtime and no CLI diagnostic output corrupts stdio.
- Later, only with explicit approval, use the opt-in **read-only** 2B.2B suite with its environment and organization locks, request allowlist, redaction and isolated home. Test saved/draft app WhoAmI and query paths. It cannot verify interactive identity, registration writes, real revocation or broker behavior. Keep failure injection synthetic. Any future write exercise needs separate authorization, dedicated test-owned records and reconciliation; do not expand the read-only allowlist.
- In an experimental VS instance on supported hosts, test solution/document open, automatic generation, inactive and active editors, tree restore, deliberate click and keyboard expansion, refresh, filters, registration review, explicit generation, SQL/FetchXML/OData, trace open/poll/restore, sign-out and account switch from VS and separate CLI. Observe provider window count, cancellation and immediate deliberate retry, owner focus, shutdown, visible recovery, stale command state, disabled network and hidden toolbar fallback. Exercise browser and supported WAM separately. Check screen reader, keyboard-only, dark/light/high contrast, high DPI, long translated text and RTL. Use a controlled non-writing registration harness until writes are approved.

## Alternatives and delivery

| Alternative | Trade-off / recommendation |
| --- | --- |
| Flip `false` to `true` or catch all 401s in Web API | Small diff but misses typed IPC/LSP, prompts during automatic work, cannot bind plans and risks duplicate writes. Reject. |
| Preflight WhoAmI for everything | Verifies organization at a point in time, not authorization or future identity. Adds latency and still races. Limit to test, pin and justified sensitive verification. |
| Centralize all execution and tokens in a new broker process | Would reduce per-process acquisitions, but adds availability, serialization and credential-handling complexity. Keep warm backend, local typed services, shared revisions and one VS prompt owner. |
| Keep OData-owned provider UI with VS confirmation sent ahead of every run | Retains two prompt owners and interrupts successful silent runs. Prefer typed challenge on demand and matched client/server migration. |
| New always-visible custom WPF toolbar / global modal | Richer visuals, but ignores existing shell commands, customization and accessibility costs. Reuse native controls and contextual notices; prove layout before adding controls. |
| Backport the entire architecture to 2.10 | Unnecessary risk. If separately requested, isolate a narrow servicing fix for explicit Explorer/registration pre-dispatch recovery with no general write retry. Do not ship branch-only revision assumptions in a release patch. |

### Independently deliverable milestones

| Slice | Deliverable and exit gate | Depends on |
| --- | --- | --- |
| M1 — **implemented** | Offline characterization, provider/transport facts and redaction, CLI mapping, exit alignment (including exit 6) and schema/README alignment. No interaction behavior or backend wire code changes. See [M1 implementation](#m1-implementation). | None |
| M2 — **implemented** | [Profile identity and CLI lifecycle](#m2-implementation) (D2/D6): immutable profile IDs and catalog migration; revision, MSAL partition, tenant hint and WAM marker keyed by ID; rename and cosmetic edits preserve authentication, identity edits invalidate it; `env add` saves only, with `--login` and `--use`; first-profile auto-selection only; `env remove` confirmation with `--yes`/`-y`, clearing a removed selection without fallback; failed login keeps the saved profile; isolated draft testing. Names stay on the wire. | M1 |
| M3 — **implemented** | [Operation binding, dispatch evidence and backend protocol v2](#m3-implementation): revision-aware common binding, dispatch outcome on every backend and CLI error, guarded WhoAmI once per binding and a matched backend/VSIX handshake. Backend references use profile IDs; ID-based bulk save distinguishes rename, edit, removal and recreation. LSP protocols still take names (M7). | M2 |
| M4A — **implemented** | [Visual Studio authentication coordinator and contextual recovery](#m4a-implementation): one VSIX-owned coordinator for every interactive sign-in, a themed confirmation dialog, explicit Sign in and Switch account commands, the account hint and sign-in reason on `signInRequired`, write-aware recovery and a testable backend boundary. Consumers are not migrated. | M2–M3 |
| M4B — **implemented** | [Explorer environment picker, InfoBars, Explorer recovery and toolbar synchronization](#m4b-implementation): a reusable picker above the solution picker, native tool-window InfoBars driven by observed authentication status, unified unresolved-environment recovery (Create environment, Select existing environment, Dismiss), Explorer as the first migrated consumer (one check per load, prompts only for the user's Refresh or expansion, in-place recovery after sign-in) and the toolbar combo stale-name fix. Editor InfoBars move to M6/M7 with their consumers. | M4A |
| M5 — **implemented** | [Registration/unregister, web resources and bound repositories](#m5-implementation). Authenticate and bind before the first remote lookup; stop and report partial or uncertain outcomes without replaying writes. | M3–M4A (M4B for notices) |
| M6 | SQL/FetchXML runs and page binding, generation, completion, trace and scoped notices. Ship by consumer with automatic vs explicit tests. Audit PAC retries separately. | M3–M4A (M4B for notices) |
| M7 | All LSP status changes and OData run challenge/stamp migration, capture invalidation, no server UI. Package both sides together. | M3–M4A (M4B for notices) |
| M8 | Phase 2A resolver precedence, repository-bound selection, referenced IDs, organization checks and migration of existing VS solution/project scopes across hosts. Re-run cross-process, package, UX and performance gates before release. | M2–M3 and migrated consumers |

### Milestone dependency review

The approved decisions changed the order after M1. The rationale below describes the M1 baseline:

- **Immutable profile IDs move ahead of the protocol work.** Today the profile name is an input to every durable authentication key: the MSAL cache partition and WAM account file (`A/Authentication.cs:270,311–314`), the tenant hint (`A/TenantDiscoveringAuthentication.cs:119–122`), the revision store (`A/AuthenticationRevisionStore.cs:17–30,73–76`; `A/DataverseEnvironmentConnection.cs:14`; `A/RevisionedEnvironmentAuthentication.cs:14,20,29`), the catalog and current selection (`A/ProfileStore.cs`, including legacy `profile-{name}.json`) and the backend/LSP `environment` fields. D6 requires rename to preserve authentication, so these keys must change before anything binds to them. The organization URL already participates in the cache keys, so a URL edit already invalidates and stays an identity edit.
- **M3 depends on M2**, not only M1. Its binding and handshake should carry the profile ID from the first protocol revision; otherwise the private protocol changes twice.
- **M4 depends on M2 and M3.** The unified unresolved-environment recovery UX needs stable IDs to tell a renamed profile from a removed one, and the D6 removal rule (clear without fallback).
- **M2 must migrate all cooperating stores together.** Test interrupted migration, duplicate names, old processes and remove/recreate in isolated homes. Invalidate old name-based readers before publishing ID-based state; never merge credentials by URL or infer identity from a reused name. Until M3, resolve the name at the boundary and reject stale references. Do not ship mixed-version access that bypasses revision isolation.
- **D2 removes the old M2 interaction flags, not the host-policy tests.** M2 makes `env add` save-only by default, limits CLI interaction to `env login` and explicit `--login`, and verifies silent ordinary commands, isolated drafts and no app-to-user fallback in terminals and pipelines.
- **M8 shrinks.** Profile identity and lifecycle move to M2; M8 keeps resolver precedence, repository-bound selection and the VS scope migration.
- **D4 simplifies M5.** No continuous monitoring, per-request WhoAmI or privilege prompts. Authenticate and bind once before writes, allow silent renewal, and stop with a partial outcome if interaction is required after the first write.

After M3:

- **M4** can call `auth.prepare` before an explicit operation, key prompt coalescing and the unresolved-environment UX by `profileId`, and interpret `signInRequired`, `bindingChanged`, `profileNotFound` and `profileChanged` without parsing messages. Expected-epoch sign-in, account hints and the coordinator remain M4 work. The VSIX already refuses to replay anything except an unbound, `notDispatched` request without consumed input.
- **M5** uses one `auth.prepare` (optionally `verify`) per registration and passes its `binding` to every write. A `bindingChanged`, `signInRequired` or `unknown` outcome after the first write stops the sequence and reports the partial result. No new backend primitive is needed.
- **M6** moves SQL/FetchXML paging and generation onto bindings; `sql.page` and `sql.plan` already take `profileId`.
- **M7** still changes three LSP protocols from names to IDs. Until then a rename leaves editors bound to the old name, which then resolves to nothing (or to a new ID) and reloads; it cannot reach the old partition.
- **M8** resolves repository-bound selections to a `profileId` and reuses the backend contract unchanged.

After M4A:

- **Consumers adopt the coordinator by beginning an `AuthenticationGesture` where the user acts** (command handler, click, keyboard expansion) and passing `allowInteraction: false` from automatic paths. No consumer needs its own semaphore, prompt or retry. Writes sent through `CliDataverseConnection` mark the gesture automatically, so M5 gets the "stop after writes began" rule without new plumbing.
- **M4B subscribes to `StateChanged`** for InfoBars and Explorer status. It needs no new backend operation; the event is keyed by profile ID, so rename does not orphan a notice.
- **M5 and M6 replace the remaining `allowInteraction: true` flags** in `PluginRegistrationService`, `WebResourceRegistrationService` and `PluginCodeGenerator` with explicit classification. Since M4A, `true` without an ambient gesture is already treated as background work, so these flags can no longer open UI from automatic paths; M5 additionally authenticates before the first registration lookup.
- **M7** maps LSP "sign-in required" status onto `ReportSignInRequired`, so editors share the same once-per-profile notice.

After M4B:

- **Status is observed, never fetched.** `AuthenticationCoordinator.GetStatus` and `Report` give every consumer the same per-profile status. M5–M7 call `Report` (or let `PrepareAsync` record) and the Explorer picker and InfoBar follow automatically; they add no UI of their own for the selected environment.
- **Editor InfoBars belong to M6/M7.** They need the editor consumers to classify their own automatic and explicit work first. They reuse `EnvironmentNotice` and the same notice keys.
- **M5** can use the Explorer pattern for registration: one `PrepareAsync` under the command's gesture before the first lookup, and `IsAuthenticationFailure` to report without stack traces.

Do not enable repository-bound writes before the corresponding safeguards exist. Each matched protocol change ships with both ends and package tests; remove obsolete paths rather than support indefinite parallel contracts. Future MCP consumes these rules; this milestone does not implement MCP.

## Approved decisions

The design was approved with the following decisions. They supersede the corresponding recommendations above where wording differs.

| Decision | Approved choice |
| --- | --- |
| D1 — Servicing scope | CLI v3 only. No separate servicing branch. |
| D2 — Interaction defaults | The standalone CLI signs in through explicit `env login` (also requested by `env add --login` under D6). Ordinary commands attempt silent authentication and return actionable failures when interaction is required. No `--interactive` or `--non-interactive` flags. Application authentication never falls back to delegated authentication. In the VSIX, explicit operations support contextual authentication recovery; background operations show actionable non-modal notifications; explicit sign-in commands need no redundant confirmation. |
| D3 — Broker and cancellation | Approved as proposed: browser fallback only for confirmed broker unavailability under an allowed policy; duplicate suppression by gesture/flight, not time; cross-process exclusion, not distributed confirmation UI. |
| D4 — Identity and safety | Authenticate before sensitive operations and bind them to the environment and identity. Silent renewal is allowed. If interactive authentication becomes necessary after writes begin, stop and report the partial outcome. No continuous monitoring, no additional per-request WhoAmI calls and no privilege-based prompts. Destructive confirmations remain a separate policy. |
| D5 — Protocol and UX | Approved as proposed, including reuse of the existing VS toolbar. Refined at M4A: keep the toolbar combo (sync fix in M4B), add an Explorer environment picker in M4B, keep the environment editor as the only configuration UI and use native InfoBars; see [Revised UX decisions](#revised-ux-decisions-approved-with-m4a). |
| D6 — Profile lifecycle | Immutable internal profile IDs independent of display names. Rename preserves authentication. Selection and authentication are independent. `env add` saves by default and authenticates only with `--login`. Only the first profile is selected automatically; `--use` selects explicitly. Saved profiles are retained after a failed login. Removal requires confirmation, bypassable with `--yes`/`-y`. A removed selection is cleared without automatic fallback. The VSIX uses one recovery UX for unresolved environments: Create environment, Select existing environment and Dismiss. Cosmetic edits preserve authentication; identity-related edits invalidate it. Draft connection testing stays isolated. `env edit` remains a documented future enhancement. |
| D7 — Diagnostics | Approved as proposed: expanded closed error schema, codes and exits; safe-to-repeat meaning of `retryable`; restrictive reference disclosure; exit 6 for semantic validation. |
| D8 — External boundary | Approved as proposed: PAC identities stay independent; no text-driven replay of effectful PAC operations. |

## M1 implementation

M1 is implemented in the CLI repository only. Interaction behavior, the VSIX and backend wire codes are unchanged.

### What changed

| Area | Before | After |
| --- | --- | --- |
| MSAL classification (`A/AuthenticationDiagnostics.cs`, new) | Silent acquisition discarded the challenge reason; sign-in and app token failures lost provider details. | Account lookup distinguishes `noSession`, `accountUnavailable` and `accountAmbiguous`. `MsalFailures.SignInRequired` maps UI-required classifications to `interactionRequired`, `additionalAction`, `consentRequired` or `passwordExpired`. `MsalFailures.Classify` returns a typed `AuthenticationFailureException` for configuration, rejected app credentials, policy, outage, network, timeout or unknown failure. |
| Provider facts | Discarded. | `ProviderDiagnostics` keeps only explicitly recognized OAuth/MSAL codes, up to eight numeric `AADSTS` codes, the Entra correlation ID (GUID only), HTTP status and `Retry-After` (capped at one hour). [Entra guidance](https://learn.microsoft.com/en-us/entra/identity-platform/reference-error-codes) separates the OAuth error from diagnostic numbers and arbitrary `error_description`. Never read MSAL `Message` or use AADSTS numbers as control flow. |
| Dataverse errors (`A/EnvironmentProfile.cs`) | `DataverseClient` turned a 401 into `SignInRequiredException`. | Inspect at most 4096 bytes of the failure stream with `Utf8JsonReader` and a two-second diagnostic deadline. Keep only `error.code` (eight hex digits, optional `0x`, normalized to lowercase), a GUID service request ID and `Retry-After`. A 401 stays a response failure: `auth.token_rejected` (user) or `auth.rejected_app` (application). A tenant discovery request carries no token; its failure is not token rejection. |
| Exception types | Configuration, credential and broker failures shared `ConnectionConfigurationException` or `ConnectionException`. | New `InvalidAppCredentialException`, `AuthenticationMethodUnavailableException` (both still `ConnectionConfigurationException`) and `AuthenticationChangedException` (still `ConnectionException`). Revision-file corruption is `AuthenticationFailureException(StorageUnavailable)`. |
| CLI mapping (`C/CliErrors.cs`) | Generic messages, suggestions not target-aware; inconsistent app 401 results. | Quote the resolved environment (`xrmtools env login --env "Contoso Dev"`), direct draft users back to the draft test, and never suggest user login for application targets. Distinguish invalid scope (2), rejected app credentials (3), policy denial (4), outage (7) and timeouts (8). See [README](../../src/XrmTools.Cli/README.md#output-and-errors). |
| Query validation | SQL compiler and planner rejections shared exit 2; structurally invalid FetchXML was exit 6; Dataverse query rejections were `dataverse.failed` (7). | Exit 2 for invalid input (`ParseAndValidate`, `CheckParameters`, local FetchXML structure). Exit 6 `query.validation_failed` for metadata binding or HTTP 400/422 with a [recognized query validation code](https://learn.microsoft.com/en-us/power-apps/developer/data-platform/reference/web-service-error-codes). Unknown 400s remain 7; HTTP 401/403 and 404 keep their own classifications. |
| Commands | SQL, FetchXML and `env whoami` rewrapped a 401 into sign-in or generic failures; `env login` rewrapped any `ConnectionException` as "Entra sign-in failed." | Rewraps removed; the central mapper decides by target. Local failures during login are reported as local (`file.access_denied`), not as provider rejections. |
| Backend (`C/BackendServer.cs`) | `sql.page` and `profiles.test` returned `signInRequired` for a 401 through FetchXML and WhoAmI rewraps. | The v1 error mapper preserves that wire code for exactly those two operations, without wrapping successful calls or replaying requests. |

### Error object

Added fields: `reason`, `provider` (`entra` or `dataverse`), `providerCode`, `entraCodes` and `retryAfterSeconds`. `retryable` means safe to repeat the **whole command** without intervention, not merely a transient cause. Never advertise automatic retry after publishing rows, saving a profile or starting interactive sign-in. Atomic file output does not publish partial rows. The closed schema lists every field and every `reason` value. Limit credential reference hints to safe names in local terminal output. Never echo an arbitrary provider field just because it looks like an identifier. `stage` and `outcome` remain M3 work. (M3 added `outcome`; `stage` was not needed and is not emitted.)

### Verification

- `Tests/AuthenticationDiagnosticsTests.cs` drives the real MSAL client against a fake token endpoint with a unique client ID per test: `invalid_client`, `access_denied`, non-JSON 400, 429/503 with `Retry-After` (one request; MSAL's throttle cache fails the next one locally), 500 (MSAL retries once, two requests) and `HttpRequestException`. It also covers UI-required reasons, sign-in suggestions for saved, draft and unresolved targets, credential name redaction, every kind-to-exit mapping, Dataverse code/status mapping, the 4096-byte envelope bound and schema completeness.
- Fault injection used fake endpoints and isolated profiles, not installed binaries or a live account. The app-only FetchXML fixture observed one grant, one page request and zero delegated calls for both success and HTTP 401. The rejected token produced `auth.rejected_app`, no login suggestion, no raw body and no replay.
- `tools/Verify-XrmTools.ps1 -IncludeLiveTests` passed the Release build and all five offline projects: Core 330, Meta.Xsd 34, XrmTools 965, WebApi 4 and CLI 1,282 passed (2,615 total passed, zero failures). The only skip was the optional CLI OData ABNF corpus. VSIX and payload inspection and x64/ARM64 CLI, backend, SQL, FetchXML and OData language-server smoke tests passed.
- The read-only app-only sandbox suite passed 23 of 23. An unknown column in `sql validate --env` exited 6 at metadata binding. An unknown FetchXML column returned HTTP 400 with Dataverse code `0x80041103`, now asserted as `query.validation_failed` (exit 6) with a GUID correlation ID. Unknown tables remained exit 5. These checks did not exercise live delegated login, WAM, installed VSIX interactions or writes.

### Performance

No additional token, metadata, WhoAmI or preflight request is needed. A small shared invocation object tracks the resolved target and effects; partial output is recorded on the first page flush, not per row. SQL checks parameters once before environment access and reuses the result. The Dataverse error reader inspects at most 4 KiB on failure only. No CLI retry was added; MSAL's own 5xx retry and throttle cache are unchanged. The request counts above are deterministic checks, not a latency benchmark.

### Remaining limitations

- Runtime `EnsureSuccessStatusCode` paths and `ExplorerTableMetadataReader` still produce generic failures without Dataverse codes.
- The VSIX still sees the unchanged backend codes; richer backend detail ships with M3. (Resolved in M3.)
- `sql.page` and `profiles.test` keep the legacy `signInRequired` wire code for a Dataverse token rejection. (M3 reports `tokenRejected` with `outcome: responded` instead.)
- `auth.grant_revoked` and `env.ambiguous` from the proposed table are not emitted: MSAL gives no reliable revocation signal, and ambiguity needs the M8 resolver.
- `cli.invalid_configuration` was kept instead of renaming it to `env.invalid_configuration`.
- M1 still used names for authentication keys; M2 replaces them.

## M2 implementation

### Identity and local storage

`Connections/ProfileStore.cs` separates `CatalogFile` on disk from `ProfileCatalog` on the v1 wire. The version 2 file holds an ordered `Entries` array of `{ Id, Generation, Configuration }`, optional `CurrentId`, catalog `Revision` and existing `VsixImports`. No ID or generation appears in CLI results, profile wire objects or editor notifications. Three values serve different purposes:

| Value | Lifetime and use |
| --- | --- |
| Internal profile ID | A fresh GUID for each insertion, including an import or re-add of a previously saved object. Names and URLs are not identity. Selection, the mapped revision and cache partitions follow this ID. |
| Authentication generation | Starts at zero. A saved organization, method, client, tenant, application credential reference/prefix or certificate setting change advances it under the catalog lock. Changing the configuration back cannot reopen an earlier partition. |
| Catalog revision | Optimistic concurrency token for bulk saves, not an authentication revision. Selection changes do not invalidate unrelated sessions. |

The Phase 1G odd/even mapped counter remains separate. `AuthenticationRevisionStore.ForProfile` shares it by ID. `Authentication.cs` includes the ID/generation, cache location, client, tenant and organization in the MSAL and WAM keys; `TenantDiscoveringAuthentication.cs` isolates the tenant hint by partition, client and organization. A rename preserves the ID, generation and sign-in files but advances the counter so old name-bound consumers revalidate (M3 stops advancing it; every consumer now keys by ID). The same partition survives an unchanged configuration save. Removal or an identity edit retires it before deleting matching CLI-owned local files. The cleanup does not enumerate or delete external secrets, Windows credentials, certificates or broker accounts.

### Migration and recovery

1. Read `profiles/catalog.json` once on the normal path. For an unversioned catalog or standalone `profile-*.json` files, acquire `.profiles.lock` and re-read before assigning identities. Preserve catalog order, import history and the selected name's case-insensitive match. Use ordinal file order for standalone profiles; an absent or unmatched standalone `current` stays unselected. Do not select an existing unselected profile during upgrade.
2. Generate independent IDs, never hashes of names or URLs. Migration is deterministic in ordering, selection and the single result seen by competing processes, **not** in GUID values across independent copies. Fence old name-based readers through the legacy mapped counters. Never copy a token cache, tenant hint or broker marker to an inferred identity. A delegated user runs `env login --env <name>` once again; application references are kept without dereferencing them.
3. Flush a unique same-directory temporary file, check cancellation, then replace the catalog atomically (move for the first publication). A competing reader can finish its old snapshot. Dispose mutation leases in reverse order. Before publication the original is authoritative; afterwards the new file is authoritative even if cleanup is interrupted. Ignore orphan temporary files, recover abandoned odd counters under their writer locks, and never rebuild a malformed or unsupported catalog from stale standalone files.

**Windows finding:** `File.Move(..., overwrite: true)` intermittently failed with access denied during five-process migration. A single held reader reproduced it even with `FileShare.Delete`. `File.Replace` succeeded with the same handle open. The held-reader test and five-process migration test then passed ten consecutive paired runs. The process test checks one legacy revision advance, unchanged catalog bytes on another read and distinct identities for two profiles sharing a URL.

**Compatibility:** an isolated M1 executable (`20c5715`) rejected both `env list` and `env add` against the migrated fixture with exit 2; the attempted write left its bytes unchanged. Upgrade cooperating processes together. For rollback use a pre-upgrade configuration copy in a separate home. Name-based files, retired revision files and some OS secure-store entries can remain unreachable; retirement does not claim physical erasure or remote sign-out. A local cleanup failure after publication reports that the catalog was already saved.

### CLI and host behavior

- `env add` saves without authenticating and selects only on an empty catalog or with `--use`. `--login` is explicit delegated consent after commit. A failed or cancelled login retains the profile and independent selection; retry `env login`, not `env add`. The old `--no-login` option is removed. Application profiles reject `--login` and never fall back to delegated sign-in.
- `env test <name>` uses silent WhoAmI. An application draft with `--url` uses only its supplied configuration. A delegated draft has no saved session and returns `auth.sign_in_required` without launching UI. The existing explicit v1 Visual Studio draft method still uses a separate temporary cache.
- `env remove` confirms the resolved name and URL on stderr, accepts only an affirmative answer, and checks the same saved object again under lock. Decline/EOF exits 130. Non-terminal, JSON and file-output paths require `--yes` / `-y` or exit 2. Removing the current profile clears selection without fallback.
- Backend v1 and all three editor protocols still take names. SQL, FetchXML and OData metadata resolve the name and URL on selection, discard superseded resolutions, and include the internal ID and mapped revision in local cache keys. The completion path uses the mapping, not a catalog lookup. An old name/URL cannot load metadata for a replacement ID. Explicit sign-in/out recheck the saved binding under the mutation lease; ordinary silent renewal does not perform that extra read.
- **v1 limitation:** `env rename` and `profiles.rename` are explicit renames. `profiles.save` only describes the final rows and expected revision. It matches existing names case-insensitively and treats an unmatched name as a new row. The VS bulk editor cannot prove a rename versus delete/add; never guess from position or URL. A delete/re-add with identical name and settings inside one unpublished edit is indistinguishable from no change. M3 owns matched ID-aware wire binding (resolved in M3). Repository selection, VS interaction changes and `env edit` are not part of M2.

### Measurements

Windows ARM64, .NET 11.0.1, Release `dotnet xrmtools.dll`, isolated synthetic homes with a selected Dev profile and either zero or 49 other profiles. M1 at `20c5715` and M2 used equivalent already-published catalogs. Two runs per build in M1/M2/M2/M1 order for each size, redirected pipes, no credentials or network. Each run discarded three startup samples per command and 100 warm requests. Values are pooled median / p95 in milliseconds; startup includes process launch and output, warm resolution is a unique-ID request and response over one persistent backend per run.

| Operation | Samples per build and size | M1, 1 profile | M2, 1 profile | M1, 50 profiles | M2, 50 profiles |
| --- | ---: | ---: | ---: | ---: | ---: |
| `--version` | 42 | 57.679 / 65.124 | 53.515 / 60.891 | 55.365 / 59.693 | 55.351 / 64.088 |
| `env list -f json` | 42 | 108.514 / 116.255 | 115.499 / 157.071 | 108.690 / 122.431 | 108.600 / 116.993 |
| `profiles.resolveUrl` | 2,000 | 0.209 / 0.297 | 0.238 / 0.361 | 0.440 / 0.650 | 0.456 / 0.675 |

Warm resolution added 0.029 ms and 0.016 ms at the median respectively. It still opens one authoritative snapshot, now decoding and validating IDs and generations. No timestamp cache or watcher is needed. Listing and default selection now resolve from one snapshot instead of two. The one-profile list median increased by about 7 ms and its p95 by 41 ms; the increase was not present at 50 profiles. Startup tails varied between runs and these measurements do not isolate a cause. They exclude migration and interactive sign-in. No new token, WhoAmI, metadata or network preflight was introduced.

### Verification and boundaries

`tools/Verify-XrmTools.ps1 -IncludeLiveTests` passed the Release build, VSIX inspection and both win-x64 and win-arm64 CLI, backend v1 and SQL/FetchXML/OData LSP smoke runs. Offline: **2,637 passed**, zero failed (Core 330, Meta.Xsd 34, XrmTools 965, WebApi 4, CLI 1,304); only the optional OData ABNF corpus was skipped. All **23 read-only live tests** passed using isolated homes and application credentials. The benchmark project also built.

Offline cases cover migration contention, cancellation, invalid snapshots, imported references, rename and reuse, generation changes and reversal, stale login/logout, tenant hints and synthetic WAM/cache files, prompt rejection, saved versus draft testing, unchanged wire fields and late editor selection. No live delegated login, WAM, Keychain/Secret Service, installed VSIX interactions or Dataverse writes were exercised.

## M3 implementation

M3 changes the private backend protocol, the VSIX client and the CLI error object together. It does not add VS dialogs, toolbar changes or Explorer UX (M4), and LSP protocols still take names (M7).

### Operation binding

`C/BackendConnections.cs` defines `OperationBinding`: profile ID, stable authentication revision and a 22-character stamp. The stamp is the first 16 bytes of SHA-256 over a domain label, the profile ID, its authentication generation and the authenticated principal, base64url-encoded. It is deterministic, so a host can hold it across requests, and one-way, so neither the principal nor a token crosses the protocol. Hosts treat the string as opaque.

| Step | Network cost | Behavior |
| --- | --- | --- |
| `auth.prepare` | None beyond silent token acquisition (usually a cache hit) | Acquires a silent lease, checks the revision is stable and returns the binding. Fails with `signInRequired` before any Dataverse request when interaction is needed. |
| `auth.prepare` with `verify` | One WhoAmI per binding | Sends WhoAmI under the new binding and caches the result with it. Another verify of the same binding returns that result without a request. A new principal, revision or generation yields a new binding, so cached evidence can never describe another identity. |
| Bound `http.send` | One token lookup, no extra request | Rejects a different profile ID before authentication. After silent acquisition it compares revision and stamp, then sends with the same checked lease (`VerifiedLease`), so binding does not add a second acquisition. The revision is checked again immediately before the HTTP handoff. |
| Unbound `http.send` | Unchanged | Kept for reads and the existing VSIX paths that do not need a stable identity across steps. |

Silent renewal for the same principal keeps a binding valid. A token whose principal differs from the one remembered for the current revision advances the shared Phase 1G revision, so every binding to that profile, in every process, fails as `bindingChanged` before dispatch. The remembered principal survives eviction of a rejected token. Sign-in, sign-out, removal and identity edits change the revision or generation. A rename, cosmetic edit or selection change changes neither: the M2 store no longer advances the counter for a rename, because every backend reference is now an ID. There is no background monitoring and no per-request WhoAmI.

### Dispatch evidence

`Connections/DispatchEvidence.cs` keeps an ambient, per-operation record with three outcomes. `DataverseWebApi` marks the operation as dispatching immediately before `HttpClient.SendAsync` and as responded once response headers arrive. Failures before the handoff stay `notDispatched`. A request that was handed off without a response, including a timeout, cancellation, connection reset or a failure while streaming an upload, is `unknown`. A revision change discovered after a response is `bindingChanged` with `responded`. The backend attaches `outcome` to every `error` event. The CLI starts tracking after parsing and reports `outcome` whenever a command resolved an environment; human output adds that a request may have reached Dataverse when it is `unknown`. An `unknown` outcome also clears `retryable`, so a transient failure such as a connection reset is only advertised as safe to repeat when nothing was sent or every request was answered.

The VSIX replays a request automatically only if it was unbound, failed with `signInRequired`, has outcome `notDispatched` and the transport has not started streaming its body (`CliBackendException.IsReplayable`). Everything else surfaces to the caller. No write or batch is replayed by the backend.

### Protocol version 2

- `hello` is mandatory and handled before any other request. A missing or different version returns `protocolMismatch` with the backend's `version: 2` and a reinstall instruction. The VSIX treats a different reply as a permanent mismatch for that backend path and stops relaunching it.
- Saved profiles are addressed by `profileId`. `profiles.list` returns IDs and `currentId`; `profiles.use`, `auth.signIn`, `auth.signOut`, `http.send`, `sql.*` and `explorer.*` take `profileId`. An optional `organizationUrl` rejects a request whose profile URL changed (`profileChanged`).
- `profiles.save` takes ID rows and `currentIndex`. A known ID with a new name is a rename. An identity-related change rotates only that profile's generation. A row without an ID is new, even if it repeats a removed profile's name, URL and settings, so recreation never inherits sign-in state. Omitted IDs are removed. Unknown or duplicate IDs are rejected as invalid rather than treated as a concurrent removal; a stale catalog revision is `profileChanged`. This resolves the M2 bulk-save ambiguity. Imports reject rows that claim an ID.
- Removed: `profiles.rename`, `profiles.resolveUrl`, `auth.identity` and the special case that rewrote a Dataverse 401 into `signInRequired`. New: `auth.prepare`. `profiles.test` keeps its isolated draft behavior.
- Error codes: `signInRequired`, `missingCredential`, `wamUnavailable`, `bindingChanged`, `profileNotFound`, `profileChanged`, `tokenRejected`, `forbidden`, `throttled`, `dataverse`, `authenticationFailed`, `network`, `timeout`, `configuration`, `connection`, `transport`, `cancelled`, `protocolMismatch` and `internal`. Dataverse failures carry `httpStatus`, `correlationId` and `providerCode` when known. Messages are written locally; remote bodies, principals and tokens are not forwarded.

VSIX consumers changed accordingly: `DataverseEnvironment.ProfileId` (not shown in property grids) carries the ID. `CliDataverseConnection.PrepareAsync` replaces `GetPrincipalAsync`; the OData service compares bindings instead of principals for capture reuse. The environment editor saves by ID and keeps the original ID on drafts. Resetting sign-in for an unsaved environment explains that it must be saved first. Completion treats the new authentication and protocol codes as "unavailable", not as errors.

### Verification

New offline tests cover: preparation without Dataverse requests, one WhoAmI per binding, stale stamp/revision/profile bindings rejected before dispatch, a different principal after token rejection invalidating the revision, silent renewal keeping the binding, rename keeping bindings while removal and recreation do not, unknown and duplicate IDs in bulk save, ID-based selection, post-dispatch 401 as `tokenRejected`/`responded`, a handler failure after handoff as `unknown`, upload cancellation before handoff as `notDispatched`, mandatory handshake and mismatched versions, CLI `outcome` reporting and ambient dispatch tracking. VSIX tests cover catalog loading by ID, draft IDs, unsaved reset, replayability and local rejection of requests without a profile ID.

`tools/Verify-XrmTools.ps1 -IncludeLiveTests` passed the Release solution build (VSIX 89.6 MB, 664 files), all offline projects — Core 330, Meta.Xsd 34, XrmTools 974, WebApi 4 and CLI 1,318 (**2,660 passed**, zero failed; only the optional OData ABNF corpus skipped) — and both win-x64 and win-arm64 CLI, backend and SQL/FetchXML/OData LSP smoke runs. The backend smoke now checks that a request before `hello` and a version 1 `hello` both fail with `protocolMismatch`, and version 2 succeeds. All **23 read-only live tests** passed with isolated homes and application credentials. No delegated sign-in, WAM, installed VSIX, real profile directory or Dataverse write was involved.

### Measurements

Windows ARM64, .NET 11.0.1, Release builds of M2 (`80138ea`, exported with `git archive` into an isolated directory) and M3, isolated synthetic homes with 1 or 50 profiles, no credentials or network. Backend startup is process launch, `hello` and the first `profiles.list` (20 samples after 3 warm-ups per run); warm is 1,000 `profiles.list` round trips after 100 warm-ups. Two runs per build in M2/M3/M3/M2 order; median / p95 in ms per run:

| Measurement | M2 | M3 |
| --- | --- | --- |
| Startup, 1 profile | 143.7 / 168.1; 157.3 / 238.4 | 149.7 / 182.5; 139.2 / 174.7 |
| Startup, 50 profiles | 227.2 / 283.0; 135.7 / 147.0 | 178.4 / 202.6; 156.4 / 224.1 |
| Warm list, 1 profile | 0.376 / 0.578; 0.396 / 2.860 | 0.386 / 0.788; 0.325 / 0.471 |
| Warm list, 50 profiles | 0.526 / 0.919; 0.511 / 0.900 | 0.714 / 1.497; 0.529 / 0.985 |

The differences are within run-to-run variation. The M3 list includes an ID per profile and the selected ID.

BenchmarkDotNet (`--inProcess --job Short`), backend relay of unbound `http.send` against the in-process stub:

| Scenario | M2 mean / allocated | M3 mean / allocated |
| --- | --- | --- |
| Small GET | 213.5 µs / 17.49 KB | 212.5 µs / 18.15 KB |
| 8 MiB download | 1.84 ms / 17.68 KB | 2.01 ms / 18.29 KB |
| 8 MiB upload | 2.88 ms / 25.01 KB | 2.89 ms / 25.94 KB |
| Multipart batch | 317.2 µs / 26.28 KB | 340.5 µs / 27.18 KB |
| Explorer, 4 sequential relays, no delay | 1.59 ms / 190.7 KB | 1.33 ms / 192.5 KB |
| Explorer, combined backend, no delay | 396 µs / 145.3 KB | 414 µs / 145.9 KB |
| Explorer, 4 sequential relays, 20 ms stub | 93.7 ms / 255.3 KB | 93.0 ms / 196.5 KB |
| Explorer, combined backend, 20 ms stub | 31.4 ms / 148.9 KB | 31.2 ms / 149.6 KB |

The short job's error intervals overlap for every timing. Each relayed request allocates about 0.6–0.9 KB more, for dispatch evidence and per-request state; there is no extra I/O. Request counts are asserted by tests rather than timed: `auth.prepare` sends no Dataverse request, `verify` sends one WhoAmI per binding, a bound send performs one token lookup and one HTTP request, and a principal change costs one revision increment. Bound-send overhead is a profile ID comparison and a cached stamp comparison; it was not benchmarked separately because current consumers mostly send unbound requests until M4–M6.

### Release migration and rollback

- The catalog format is unchanged from M2. No profile migration runs, and an M2 CLI can read a catalog written by M3. Rename no longer advances the authentication revision, which is harmless to an M2 reader.
- The VSIX and its bundled backend must ship together. A mismatched pair fails at `hello` with an actionable message instead of misbehaving: an older VSIX (which never sends `hello`) receives `protocolMismatch` on its first request, and a newer VSIX rejects an older backend that answers with version 1. The VSIX launches only its own bundled backend, so this happens only with a partial or manually altered installation.
- External scripts that drove `backend serve` must send `hello` version 2, use `profileId` and replace `profiles.rename`, `profiles.resolveUrl` and `auth.identity` with `env rename`, `profiles.list` and `auth.prepare`. The protocol is documented as private.
- CLI JSON errors gain an optional `outcome` field; the closed schema lists it. Consumers that reject unknown fields must update their schema.
- Rollback: reinstall the previous VSIX (and CLI) as a pair. Profiles and sign-in state remain usable by M2. Bindings are in-memory only, so nothing persistent needs to be reverted.

### Remaining limitations

- LSP protocols still use names and URLs (M7). Editors resolve them to IDs internally and cannot reach a removed profile's partition.
- CLI `retryable` is cleared whenever `outcome` is `unknown`. Because the CLI does not classify each request as a read or a write, a read that timed out after handoff is also reported as not retryable; repeating it remains safe.
- `env whoami` keeps its own WhoAmI call; it does not use backend binding evidence.
- The positive VSIX sign-in-then-replay path is covered by backend tests and manual reasoning, not a VSIX unit test, because `CliBackendClient` is concrete. *Resolved in M4A by `ICliBackend`.*
- `FrameworkClient/XrmTools.Explorer.FrameworkBenchmark.csproj` was already broken at M2 and is not built by the verifier. It and its `ExplorerBenchmarkWorker` host were not exercised against protocol version 2.
- Expected-epoch sign-in, account hints, prompt coordination and every M4 UX item remain unimplemented. *Account hints and prompt coordination are implemented in M4A; expected-epoch sign-in is deliberately not (see M4A).*

## M4A implementation

M4A adds the Visual Studio side of D2 and D4: one coordinator owns every interactive sign-in started by the VSIX. It reuses the M3 `auth.prepare`/`auth.signIn` operations and bindings, adds no backend operation and no assembly, and leaves consumer migration to M4B–M7.

### Coordinator

`V/Environments/AuthenticationCoordinator.cs` is a MEF singleton used by `CliDataverseConnection.PrepareAsync`, by the replay path in `CliDataverseConnection.SendAsync` and by the explicit commands.

- **Silent first, unchanged fast path.** `PrepareAsync` makes exactly one `auth.prepare` call. On success it returns the binding; the only extra work is a lock and a set lookup. No WhoAmI, no extra token request.
- **Background never prompts.** A `signInRequired` is reported once per profile through `StateChanged(SignInRequired)`, until a later silent or interactive success raises `SignedIn`, whenever the caller passes `allowInteraction: false`, uses an application profile or **runs outside a user gesture**. This event is the M4B InfoBar and Explorer status integration point. A gesture-less `SendAsync` that receives an unbound `signInRequired` reports it the same way, without an extra `auth.prepare`. For delegated profiles the thrown error keeps its code, outcome, reason and account, and its message names the explicit *Sign in to Dataverse environment* command.
- **Gestures.** `AuthenticationGesture.Begin(operation)` marks one deliberate user action. It flows through `async` calls (`AsyncLocal`) and carries the operation text shown in the dialog. A gesture recovers at most once per profile; after that it reports the requirement instead of opening a second picker. If a sibling call of the same action failed silently before that action's sign-in finished, it checks silently once more and uses the new sign-in rather than reporting a stale requirement. **Only an ambient, still-running gesture permits a prompt; `allowInteraction: true` alone does not.** Legacy callers that pass `true` from automatic paths, notably `PluginCodeGenerator` running on save, are therefore silent. M4A begins gestures only at entry points that are always user-initiated: Sign in, Switch account, Register plugins, Unregister (project command and Explorer), Register web resources, Test connection in the environment selector, user-initiated Plugin Trace queries (not polling) and trace logging changes.
- **Gesture propagation.** Background work triggered indirectly by an explicit action must not inherit permission to open UI. Three rules enforce this:
  - A gesture is bound to its action's lifetime. `Dispose` ends it, and `Current` and the recovery check ignore ended gestures, so fire-and-forget work, timers or continuations that outlive the action report the requirement instead of prompting.
  - `DataverseEnvironmentProvider.NotifyChanged` and `AuthenticationCoordinator.StateChanged` invoke handlers under `AuthenticationGesture.Suppress()`. Explorer, editor, language-client and trace reloads started from those events run without a gesture, even when the event was raised inside one.
  - The shared sign-in flight starts under `Suppress()`, so a flight joined by several actions never carries its leader's gesture.

  Entry points that start unrelated background work from inside a gesture should use `Suppress()` for that work.
- **Selection is independent of authentication.** `IEnvironmentProvider.SetActiveEnvironmentAsync(environment)` no longer has an `allowInteraction` parameter. It persists the selection (`profiles.use` or the configured solution/project setting) and raises `EnvironmentChanged` immediately. It never calls `auth.prepare`, acquires a token, opens UI or sends a Dataverse request, so selecting a signed-out, misconfigured or unreachable environment always succeeds locally. Consumers that need the environment authenticate silently when they next use it and report an actionable requirement; *Test connection*, *Sign in* and *Switch account* remain the interactive actions. Saving in Manage Environments persists without authenticating, as before.
- **One flight per environment.** Interactive recovery is keyed by profile ID and normalized organization URL. Concurrent callers join the running flight (`JoinableTask.JoinAsync`) and share its result, so six concurrent Explorer loads produce one dialog and one sign-in. The flight starts on the thread pool, so the UI thread is never blocked and the shared task cannot deadlock under JTF.
- **The leader rechecks silently** before asking, so a sign-in completed by another flight, VS instance or `xrmtools env login` is reused without a prompt. The dialog then shows the latest `reason` and `account`.
- **No repeated prompt after cancellation.** When a flight fails or is cancelled, the coordinator records a watermark (the latest gesture sequence). Any caller whose gesture began before the watermark receives the same failure without a prompt. This covers sibling requests of the same refresh and slow calls already running. A gesture that begins later, which means a new deliberate user action, prompts immediately; there is no time-based throttle.
- **Cancellation and shutdown.** The flight continues while at least one caller still waits for it. When the last waiter cancels, the flight's token cancels the dialog or the provider sign-in. `Dispose` (VS shutdown) cancels every flight through a linked shutdown token, and the dialog closes itself on cancellation.
- **Environment switching.** A recovery that finishes after the selected environment changed keeps the sign-in but fails the operation with `environmentChanged`, so work never resumes against another target. This is conservative: it applies even when the caller named its environment explicitly. Because selection is local, switching completes immediately while a sign-in dialog is open; it does not wait for the dialog.
- **Independent profiles.** Flights are keyed per profile, and the backend's session gate is per profile identity. An open account picker for one profile delays neither silent preparation nor requests for another.
- **Writes.** `CliDataverseConnection.SendAsync` marks the ambient gesture as soon as it sends a non-GET/HEAD request that was, or may have been, dispatched. A later `signInRequired` in that gesture fails with “Sign-in became necessary after this operation started sending changes to Dataverse. It stopped without retrying. Review what was applied, sign in, and run it again.” It never prompts. Bound requests and `unknown` outcomes are never recovered or replayed, as in M3.
- **Application credentials** (`ClientSecret` or `CertificateThumbprint` in the profile) never get a picker. Recovery rethrows the original failure; an explicit Sign in returns `applicationCredentials` and offers to open Manage Environments.
- **Broker.** The owner HWND comes from `IVsUIShell.GetDialogOwnerHwnd`. WAM is used when enabled in options and an owner exists. Browser is used only after the backend reports `wamUnavailable`, never after denial or cancellation.

```mermaid
sequenceDiagram
    participant A as Explorer load A
    participant B as Explorer load B
    participant C as Coordinator
    participant D as Sign-in dialog
    participant K as Backend
    A->>C: PrepareAsync (gesture "Refresh")
    C->>K: auth.prepare
    K-->>C: signInRequired (reason, account)
    B->>C: PrepareAsync (same gesture)
    C->>K: auth.prepare
    K-->>C: signInRequired
    Note over C: A starts the flight, B joins it
    C->>K: auth.prepare (leader recheck)
    K-->>C: signInRequired
    C->>D: Confirm (environment, URL, account, operation)
    D-->>C: Sign in
    C->>K: auth.signIn (wam, owner HWND)
    K-->>C: binding
    C-->>A: binding
    C-->>B: binding
```

### Dialog and commands

- `V/UI/SignInDialog.xaml` is a `DialogWindow` using `toolkit:Themes.UseVsTheme`. It shows the operation, an optional reason, and read-only, selectable fields for the environment name, full organization URL and account (hidden when unknown). The footer explains that Sign in opens the Microsoft sign-in window and that Cancel stops the operation and keeps the current sign-in. **Sign in** is the default button and has initial focus; **Cancel** and Escape cancel. Labels have access keys and `AutomationProperties.LabeledBy`. All text comes from `Resources/Strings.resx`. Fields are text, never markup.
- **Sign in to Dataverse environment** and **Switch Dataverse account…** are added next to *Set Dataverse Environment…* in the solution and project context menus. They open the account picker (`Prompt.SelectAccount`) directly, without confirmation, and join any recovery already running for the environment. The result is shown in the status bar; cancellation is not an error.
- Cancelling Switch account leaves MSAL's cache and the WAM marker unchanged, so the previous account remains usable. Because the backend's Phase 1G revision mutation does not assume a cancelled provider call left storage untouched, the revision still advances: existing bindings become stale, the next silent prepare rebinds to the same principal, and LSP metadata reloads once.
- *Select environment* and *Manage environments* only change the selection. They no longer begin a gesture or check sign-in.

### Diagnostics

- `signInRequired` backend events now carry `reason` (`noSession`, `accountUnavailable`, `accountAmbiguous`, `interactionRequired`, `additionalAction`, `consentRequired`, `passwordExpired`) and `account`: the cached MSAL or WAM username, trimmed, at most 256 characters and without control characters. The account is a local display hint shown only to the signed-in Windows user. It is never used to select an identity, and it is not added to the CLI JSON error schema.
- A cancelled sign-in is `SignInCancelledException`, an `OperationCanceledException`, so consumers stop quietly. Expected sign-in requirements are ordinary `CliBackendException`s with a code; no stack trace is logged by the coordinator.
- The protocol stays version 2. The new fields are optional and both ends ship together.

### Testability

- `ICliBackend` is the smallest boundary: one `CallAsync` method implemented by `CliBackendClient`. `IAuthenticationHost` isolates the dialog and the owner window. The coordinator takes a `JoinableTaskFactory`, so tests run without Visual Studio.
- `T/Environments/AuthenticationCoordinatorTests.cs` has 26 deterministic cases. They cover:
  - Silent success and once-only background reporting.
  - Interactive calls without a gesture (for example save-triggered generation) never prompting or replaying, and the same call recovering inside a gesture.
  - Work that outlives its gesture, and `StateChanged` handlers that start recovery work, never prompting.
  - Prompt content.
  - Six concurrent callers sharing one prompt, and a sibling whose silent attempt failed before the shared sign-in finished reusing it rather than failing.
  - A sign-in held open for one profile not delaying silent preparation or a request for an unrelated profile.
  - Cancellation watermark, including a slow call started before the cancellation, followed by an immediate deliberate retry.
  - The per-gesture budget.
  - Writes-started stop.
  - Application credentials.
  - Explicit sign-in without confirmation, and WAM-to-browser fallback.
  - Environment change during sign-in.
  - Waiter cancellation closing the prompt, then a retry.
  - Shutdown.
  - Codes that must not prompt.
  - A shared failed sign-in.
  - The end-to-end sign-in-and-replay path through the real `CliWebApiTransport` (`http.send`, `auth.prepare` ×2, `auth.signIn`, `http.send`).
  - Bound and uncertain requests not being recovered.

  The suite passed 50 consecutive runs together with the selection tests. The six-caller case failed once in 25 runs before the sibling fix, which exposed that race; the new deterministic case covers it. The existing transport tests now use a coordinator whose host fails the test if asked to prompt.
- `T/Environments/EnvironmentSelectionTests.cs` selects signed-out, invalid-credential (application profile with a missing secret) and unavailable environments, even inside a gesture. Each selection issues only `profiles.use`: no `auth.prepare`, `auth.signIn` or `http.send`, and no prompt. `EnvironmentChanged` is raised once with no ambient gesture, and a later silent use reports the actionable failure. Scoped selection writes only settings. A selection made while another profile's sign-in dialog is open completes immediately, and the interrupted operation then stops with `environmentChanged` while keeping the sign-in.
- `BackendTests.InteractiveSignInForOneProfileDoesNotBlockAnotherProfile` holds one profile's `auth.signIn` open in the real backend and completes `auth.prepare` and a bound `http.send` for another profile meanwhile.
- `BackendTests.SignInRequirementsCarryTheReasonAndOnlyASafeAccountHint` covers the wire fields and account sanitization.

### Verification

- **Automated.** `tools/Verify-XrmTools.ps1 -IncludeLiveTests` covers all offline suites, VSIX packaging, both architecture payload smoke tests and the read-only live suite. It ran with an isolated `XRMTOOLS_HOME`; results are reported with the milestone.
- **Manual checks needed from the maintainer** in the experimental instance with a disposable profile:
  1. Expired session: run *Test connection* in the environment selector, or apply a Plugin Trace filter. Expect one dialog showing the environment, full URL, account and operation. Cancel produces no further dialog or error stack for that action; repeating the action prompts again.
  2. Sign in from the dialog with WAM enabled and disabled. Confirm the picker is owned by VS and Explorer loads afterwards.
  3. *Switch Dataverse account…* then cancel: the previous account still works without a prompt.
  4. An application profile: *Sign in* offers Manage Environments and never opens a browser.
  5. Close VS while the dialog is open: shutdown is not blocked.
  6. Light, dark, blue and high-contrast themes; keyboard-only operation (Alt access keys, Tab order, Enter, Escape); Narrator reads labels and values; 200% DPI with a long URL.
  7. Expired session: save a plugin definition that triggers code generation. Expect no dialog and no browser, an error naming *Sign in to Dataverse environment*, and successful generation after using that command.
  8. Select a signed-out environment from the toolbar and from *Set Dataverse Environment…*. Expect the selection to change immediately with no dialog or browser. Open editors and Explorer may report that sign-in is required; *Sign in to Dataverse environment* then restores them.

### Performance

- The successful silent path is unchanged: one `auth.prepare` round trip per prepare, as in M3. The coordinator adds a lock and a hash-set lookup. No benchmark regression is expected and none was measured separately, because the timed backend paths in the M3 benchmarks do not change.
- The recovery path adds one `auth.prepare` (the leader's recheck) before the dialog. That is local and token-cache-only, and it avoids a needless prompt when another process already signed in. The sign-in reply's binding is used directly, so no identity request follows. Gesture-less requests that need sign-in fail without any additional backend call.

### Limitations

- **Consumers are not migrated.** Explorer, SQL/FetchXML runs and OData execution (language server, M7) keep their M3 silent behavior. Automatic work never prompts. Consequences until M4B–M7:
  - Plugin code generation no longer opens sign-in UI, even from an explicit *Run Custom Tool*, because the custom tool cannot tell that apart from a save. Before M4A it opened a browser directly. Users sign in with the explicit command and regenerate.
  - Plugin registration still runs its first lookups through the silent `IWebApiService` path before its interactive check, so an expired session usually fails with the actionable sign-in message rather than recovering. M5 authenticates before the first lookup.
  - Explorer refresh still fails with the actionable message instead of recovering; M4B adds gestures, InfoBars and reload after sign-in.
- **No notification UI yet.** `StateChanged` has no subscriber; InfoBars, the Explorer picker and toolbar synchronization are M4B.
- **Backend gate during sign-in.** The backend still holds its per-profile session gate during an interactive sign-in, so concurrent silent operations for the *same* profile wait for the picker to close. Other profiles are unaffected.
- **Selection no longer validates sign-in.** Before this change, selecting an environment could prompt. Now a signed-out selection is only discovered when a consumer next needs the environment. Until M4B adds InfoBars and Explorer status, that discovery appears as each consumer's existing error.
- **Cancelled switch advances the revision** (see above). Avoiding that would need an MSAL staging cache, which is not justified now.
- **No expected-epoch sign-in.** The flight's silent recheck and the M3 binding checks already prevent resuming under a changed identity.
- **Explicit commands join a running recovery.** Choosing Switch account while a recovery dialog is open joins it instead of forcing a second picker.

## M4B implementation

M4B makes Dataverse Explorer the first consumer migrated onto the M4A coordinator and adds the Visual Studio surfaces of the revised UX decisions: an environment picker inside Explorer, native tool-window InfoBars and a synchronized toolbar combo. It adds no assembly, no service and no backend operation. The only wire change is an optional `account` field on the `auth.prepare` and `auth.signIn` replies.

### Status model

- `AuthenticationCoordinator` keeps the last **observed** status per profile ID: `SignedIn` (with the account when known), `SignInRequired` (with the backend `reason` and account hint) or `CredentialsUnavailable` (application profiles, with the sanitized backend message). `GetStatus` reads it under a lock; it never authenticates or contacts Dataverse.
- **Unknown is not signed out.** No entry means nothing has authenticated the profile in this Visual Studio session; the picker shows *Status unknown* with its own glyph. *Signed out* is shown only for `signInRequired` with reason `noSession`, or after *Sign out*. Other reasons show *Sign-in required*.
- The status is stamped with the profile's identity settings (`ConnectionString`). A rename keeps it; editing the URL, client, tenant or credential reference drops it to unknown, so a status never survives an identity change.
- `Record` raises `StateChanged` only when the status changes, and always after an interactive sign-in, which may have chosen another account. A silent success without an account keeps the account already known.
- Recorded by: every `PrepareAsync` (success or requirement), `Report` (any consumer's authentication or application credential failure, including `CliDataverseConnection.SendAsync` for application profiles), `SignInAsync` and `SignOutAsync`. `IsAuthenticationFailure` is the shared classifier: `signInRequired`, `missingCredential`, `authenticationFailed`, or `tokenRejected` with HTTP 401. Connectivity and throttling are not authentication failures and leave the status unchanged.
- The backend's `auth.prepare` and `auth.signIn` replies now include `account`: the cached MSAL or WAM username already used for the M4A hint, sanitized the same way. It is read from the token lease the backend already holds, so it adds no request.

### Environment picker

`V/UI/EnvironmentPicker.xaml` composes the existing environment view model and Explorer's solution state into one themed breadcrumb selector beside Refresh. A shared popup has independently filtered Environments and Solutions tabs; each breadcrumb segment opens its tab, and the chevron returns to the last tab. Solutions are fetched only on the Solutions tab, cached until Explorer reloads, and discarded when their environment or identity becomes obsolete. The solution view model remains authoritative; environment selection remains local.

- **List.** Name and host on two lines with character-ellipsis trimming and the full URL as tooltip. The current environment has a check mark and a semibold name (not colour alone) and its automation name ends with “current”. Authenticated profiles show the native account or application glyph with the known identity in its tooltip; other states have no glyph. The automation name always includes the status, including unknown and signed out. Rows use the shared shell list-item style.
- **Search** filters by name or URL, case-insensitive and trimmed. Down moves from the filter to the list, Enter selects the highlighted row (or the single match from the filter), Escape closes and returns focus to the button.
- **Contextual section** for the current environment contains only the actions that apply. The closed selector tooltip retains the name, URL and status.
  - Delegated, signed in: *Switch account…*, *Sign out*.
  - Delegated, signed out or sign-in required: *Sign in*.
  - Delegated, unknown: *Sign in*, *Sign out* (nothing is claimed about the session).
  - *Edit environment…* opens the existing editor for either authentication mode. Application credentials never expose delegated actions.
  - *Test connection* remains available in the environment editor and application-credential InfoBar.
- **Footer.** *Add environment…* and *Manage environments…* open the existing environment editor, with a new row ready (named after the organization when a URL is known, focused on the name field) or with the current profile selected. The editor remains the only configuration UI.
- **Selection** calls `SetActiveEnvironmentAsync` and nothing else: local, no authentication. The picker updates from `EnvironmentChanged`, like every other consumer, so the toolbar, editor, Set Environment command and solution-scoped selection all converge on the same authoritative selection.
- **Cost.** Loading reads the local catalog once (`IEnvironmentSelection.ReadSelectionAsync`, which also returns an unresolved solution/project URL from the same read). Opening the list, filtering and rendering status read only in-memory state. A version guard discards an older load that completes after a newer one.
- All strings are in `Strings.resx`. Labels, the button's automation name (“Environment: *name*”) and the filter's hint are set from resources.

### Native InfoBars

`DataverseExplorerWindow` shows the picker's `Notice` with `ToolWindowPane.AddInfoBar(InfoBarModel)` at the top of the tool window, above the selector, and listens to `InfoBarActionItemClicked` and `InfoBarClosed`. No custom notification UI.

| Condition | Message | Actions |
| --- | --- | --- |
| No environment selected | No Dataverse environment is selected. | Create environment, Select existing environment (when any are saved), close |
| Solution or project selection names no saved environment | This solution uses *URL*, which is not a saved environment. | Create environment (prefilled with the URL), Select existing environment, close |
| Delegated profile needs sign-in | You are not signed in to *name*. / *name* requires you to sign in again. | Sign in |
| Application credentials unusable | The application credentials for *name* could not be used. *backend message* | Edit environment, Test connection |

- Each notice has a key (`none`, `unresolved:<url>`, `signIn:<profile>:<signedOut>`, `credentials:<profile>`). The bar is replaced only when the key changes, so repeated failures never stack bars.
- The close button is *Dismiss*. A dismissed notice stays hidden until its condition resolves; if the same condition recurs later it is shown again.
- Notices are only for the selected environment. They clear on sign-in, when the environment changes, and when a status becomes unknown.
- *Select existing environment* opens the picker's list with the focus in its filter.

### Explorer recovery

- **One check per load.** A full load (initialization, environment change, Refresh) creates the category roots, then calls `PrepareAsync` once for the environment before requesting any category. If that fails with an authentication requirement, no category is requested; every root shows the same concise message and stays expandable. Before M4B each category failed independently, logged a stack trace and showed the 2.10 message.
- **Only the user's own action may prompt.** The Refresh button runs under a gesture (“Refreshing Dataverse Explorer”), so its single check offers one coordinated sign-in for all categories. The tree marks expansions caused by the user's mouse or keyboard input (`PreviewMouseDown`/`PreviewKeyDown`, reset at input priority) and runs those under a gesture (“Expanding *node* in Dataverse Explorer”). Expansions restored by the tree, search or virtualization, initialization, environment-change reloads and status-driven reloads have no gesture and stay silent. Opening the solution list is also a deliberate action.
- **A read that fails later** (for example the session expires while Explorer is open) is retried once after a coordinated sign-in, only inside a gesture and only for `signInRequired`. Reads are safe to repeat.
- **Recovery after sign-in.** When the profile becomes signed in (from the picker, the InfoBar, a command, another Explorer action or another process detected by a later silent check), Explorer loads the blocked nodes in place, keeping expansion, search and the solution filter. If an interactive sign-in chose **another account**, or the user **signed out**, Explorer reloads entirely, so nothing loaded for the previous identity stays visible.
- **No obsolete results.** Each load runs under a session token that an environment change or a newer load cancels. A preparation or read that finishes for the previous environment is discarded and cannot mark or fill the current tree. M4A's `environmentChanged` check still stops any recovery that completes after the selection changed.
- **Quiet expected failures.** Authentication requirements, application credential failures and cancelled sign-ins log at most one warning line per load and never a stack trace; `ExplorerDataService` no longer logs them as errors. A cancelled sign-in shows “Sign-in was cancelled. Refresh or expand to try again.”; the next deliberate action may prompt again. Connectivity failures in the check show the backend's sanitized message once and do not prompt.
- **No selection, no work.** With no environment selected Explorer creates no roots and sends nothing; the InfoBar explains and offers recovery.

```mermaid
sequenceDiagram
    participant U as User
    participant E as Explorer
    participant C as Coordinator
    participant I as InfoBar
    participant K as Backend
    Note over E: Solution opens (no gesture)
    E->>C: PrepareAsync
    C->>K: auth.prepare
    K-->>C: signInRequired (expired, account)
    C-->>I: StateChanged → "requires you to sign in again" [Sign in]
    Note over E: Categories not requested, roots show the requirement
    U->>I: Sign in
    I->>C: SignInAsync (gesture, no confirmation)
    C->>K: auth.signIn
    K-->>C: binding, account
    C-->>I: StateChanged(SignedIn, interactive) → bar removed
    C-->>E: StateChanged → load blocked roots in place
    E->>K: category reads (http.send)
```

### Toolbar synchronization

- **Root cause (verified).** The `DropDownCombo`'s display value comes from `ManageEnvironmentsCommand`'s cached `_currentEnvironmentName`. When the user picked an item, the shell asked for the display value right after the `InValue` `Exec` returned, but the cache was only updated after the asynchronous selection finished, so the old name stayed until the shell's next idle `QueryStatus` (typically the mouse moving over the combo). Selections made elsewhere (editor, *Set Dataverse Environment…*, solution-scoped selection) never reached the cache because the command did not listen to `EnvironmentChanged`.
- **Fix.** The command writes the chosen name before its first `await`, so the shell's immediate read already shows it. It subscribes to `EnvironmentChanged` (unsubscribing on package disposal) and, on every change, updates the cache and calls `IVsUIShell.UpdateCommandUI(0)` on the UI thread, which asks the shell for its command-UI pass now. If saving the selection fails, the post-selection refresh restores the actual name. No polling, no timers, no visual-tree access. The list command already followed `EnvironmentChanged` and is unchanged.
- **Scoped selection.** With solution or project storage, opening or closing a solution changes the effective selection without any selection call. The package now raises `EnvironmentChanged` after solution open and close for those storage modes, so the toolbar, Explorer and editors follow. With Options storage nothing is raised. This is local: one catalog and settings read, no authentication.

### Verification

- `T/Environments/AuthenticationStatusTests.cs` (8): unknown until observed and reading sends nothing; rename keeps and identity edit forgets; silent success keeps the known account without an event; sign-out is a confirmed signed-out state; a non-`noSession` requirement stays distinct; application credential failures recorded without a prompt; connectivity failures are not authentication failures; interactive sign-in always announces itself with the chosen account.
- `T/UI/EnvironmentPickerTests.cs`: loading and rendering never authenticate (one catalog read, no backend call); filtering and current selection; unknown versus signed-out status; identity glyph visibility, accessible text and closed-selector tooltip; shared list styling and conditional separator; contextual actions; local selection; notice lifecycle; and stale-load protection.
- `T/DataverseExplorer/ExplorerAuthenticationTests.cs` (11), run on an STA dispatcher thread as in Visual Studio: automatic loads check once, never prompt and request no category; the user's Refresh offers one sign-in for three categories; a cancelled sign-in is quiet and the next Refresh may prompt; sign-in elsewhere loads blocked roots in place; only a deliberate expansion prompts; an obsolete environment never marks or loads the current view; another account reloads everything; the same account keeps the view; sign-out clears loaded content; no selection loads and authenticates nothing; connectivity failures are reported once without prompting.
- `BackendTests.PrepareAndSignInReportTheCachedAccountWithoutDataverseRequests` covers the new reply field.
- Existing Explorer tests moved from a URL delegate to the selected environment.
- `tools/Verify-XrmTools.ps1 -IncludeLiveTests` with an isolated `XRMTOOLS_HOME`; results are reported with the milestone.

### Performance

- **Rendering paths add nothing remote.** Showing the picker, opening the Environments tab, filtering and drawing statuses read memory only. Loading the environment picker is one local catalog read per selection change; opening Solutions loads that list on demand and reuses it until invalidated.
- **Explorer adds one local `auth.prepare` per full load**, normally answered from the backend's in-memory session without a token request; categories then reuse that session. In exchange, a signed-out environment costs one backend call instead of one failed Dataverse request per category, and no stack traces.
- **Recovery after sign-in reloads only blocked nodes.** Only an account change or sign-out reloads the whole tree.
- **Toolbar.** One `UpdateCommandUI` per selection change instead of waiting for idle.

### Manual verification in the experimental instance

Use a disposable profile home. These need a real shell and cannot be established by the automated tests:

1. **Header.** Light, dark, blue and high-contrast themes; 100 %, 150 % and 200 % DPI; a very narrow Explorer and long names and URLs. Refresh and the combined selector occupy one row; names trim while the chevron remains visible. Verify popup positioning and tooltips at narrow widths.
2. **Keyboard and Narrator.** Open each breadcrumb segment and the chevron; switch tabs, filter independently, use Down and Enter to select, and Escape or click outside to close. Check focus returns appropriately, the chevron remembers the last tab, and Narrator reads both segments, each environment's name, host, status and “current”, and the action buttons.
3. **Toolbar sync.** Pick an environment in the toolbar combo: the new name appears immediately without moving the mouse. Change it from the Explorer picker, *Set Dataverse Environment…* and Manage Environments: the combo follows each time. With solution-scoped storage, switch between two solutions bound to different environments.
4. **Expired session, background.** Open a solution with Explorer visible: no dialog or browser; one InfoBar “*name* requires you to sign in again” with *Sign in*; roots show the requirement; the Output window has one warning line and no stack trace.
5. **InfoBar sign-in.** Click *Sign in*: the account picker opens directly (no confirmation); afterwards the bar disappears and the categories load in place.
6. **Expired session, Refresh.** Exactly one confirmation for all categories; Cancel leaves a quiet message; a second Refresh asks again.
7. **Deliberate expansion** of a node after the session expires prompts once; collapsing and re-expanding by search or restored state does not.
8. **Switch account** from the picker to another account: Explorer reloads entirely. Cancel the picker: the previous account keeps working.
9. **Unresolved environment.** A solution whose `.xrmtools` URL is not saved: the picker shows “*host* (not saved)” and the InfoBar offers Create environment (editor opens with the URL), Select existing environment (picker opens) and close (stays hidden until the condition changes).
10. **Application profile with a missing secret.** The InfoBar offers Edit environment and Test connection, never Sign in; the picker shows no delegated actions.

### Limitations

- **Toolbar fix is shell-dependent.** `UpdateCommandUI(0)` and writing before the first `await` rely on the shell reading the display value synchronously after `Exec`; this is documented COM combo behavior but needs the manual check above on each supported Visual Studio version.
- **Deliberate-expansion detection is input-based.** An expansion within the same input-priority dispatch as a click or key press counts as deliberate. Programmatic expansion during that window (for example a search result expanding parents right after a key press in the tree) could prompt. The search box is outside the tree, so typing a search does not qualify.
- **Status is per Visual Studio session.** It is not persisted, so after restart every profile is unknown until first used. A sign-out by `xrmtools env logout` in another process is discovered on the next silent check, not immediately.
- **Editor InfoBars** are not implemented; SQL/FetchXML/OData editors keep their current messages until M6/M7.
- **At the M4B cut, registration and generation were unchanged.** M5 now migrates registration and web-resource deployment; plugin generation remains M6.
- **No UI automation tests.** The picker control, InfoBar wiring and toolbar combo are covered by view-model tests and manual checks; there is no Visual Studio integration test harness in the repository.

## M5 implementation

M5 adds registration recovery and operation-wide identity safety to plugin assemblies and packages, Custom APIs and their dependent components, both unregistration entry points, and web-resource deployment. The registration engine remains in the VSIX; this milestone adds no Runtime assembly, dependency or backend primitive.

### Operation boundary

- Plugin source/package parsing, package loading, assembly file reads and Web API-category validation remain before authentication. The service then resolves the selected environment without prompting and calls `IDataverseConnection.PrepareAsync` once under the command's `AuthenticationGesture`, before the first remote lookup. A cancelled recovery propagates as cancellation; authentication and application-credential failures return concise diagnostics without logging an exception stack trace.
- The resulting environment and binding are captured for the logical operation. `WebApiService` exports an internal scoped operation context; its `AsyncLocal` scope routes repository-backed and direct requests through the captured environment and binding. An environment mismatch is rejected before dispatch. The same scope covers package-prefix resolution, existing assembly/package queries, SDK-message and Custom API lookups, all registration phases, dependent step/image reads and writes, and unregistration lookups and batches.
- Project unregistration and Explorer's exact package/standalone-assembly target path both prepare once before their first query. Web-resource manifest reading stays local; one prepare/bind occurs before solution and existing-resource queries, and the scope remains active through batch writes and `PublishXml`.
- Silent token renewal remains the coordinator/backend's same-identity behavior. A changed environment, principal or authentication revision invalidates the binding; the service stops instead of silently switching targets. No per-request WhoAmI or continuous identity polling was added. PAC authentication and its independent semantics are unchanged.
- Existing request grouping, changeset transaction boundaries, phase ordering and web-resource chunk size are preserved. Batch completion is considered confirmed only for a successful outer status and one response per request. Parsed responses are disposed. Authentication or transport failure after dispatch does not replay a batch; after a write starts, errors include the existing partial-outcome recovery guidance. There is no automatic rollback.

### Verification

- The WPF failure was a test lookup across separate namescopes: `SolutionButton` is declared inside `EnvironmentPicker`, so `control.FindName("SolutionButton")` cannot resolve it. The test now resolves the child through the combined picker and verifies production collection behavior: the picker remains visible, solution selection is disabled during collection, and the same control is enabled again after cancellation. The browsing tree, selection, expansion and search restoration assertions remain intact.
- Repeated Explorer authentication runs exposed an ordering race: a delayed `SignedIn` notification could be handled after a newer `signInRequired` status and trigger recovery using that newer status as though it belonged to the stale event. `OnAuthenticationChangedAsync` now ignores notifications that do not match the coordinator's current status. The stale-notification regression is covered deterministically, and the focused deliberate-expansion test passed 10/10 consecutive runs.
- The final `pwsh -File tools/Verify-XrmTools.ps1 -IncludeLiveTests` run passed without excluding tests: Release solution build and VSIX packaging; Core 330/330, Meta XSD 34/34, VSIX 1,065/1,065, Web API 4/4, and CLI 1,321 passed with one skipped. Archive checks and packaged win-x64/win-arm64 CLI, backend, SQL, FetchXML and OData smoke tests also passed.
- The read-only Dataverse suite passed 23/23. No registration, unregistration, deployment or other Dataverse mutation was performed.

### Performance

Registration adds one operation-level `PrepareAsync`/binding before the first lookup. If that check finds interaction is required, the coordinator intentionally performs one fresh silent `auth.prepare` before presenting the dialog, so a sign-in completed concurrently can be observed; the healthy path makes no extra authentication request. Subsequent bound reads and writes reuse the operation binding, with no per-request `auth.prepare`, principal query or WhoAmI. The scoped context adds only an in-process `AsyncLocal` read on Web API sends. No dedicated registration benchmark was run; the short, normally one-to-two-batch path adds no network work after its preflight except the same lookups and writes it already required.

### Remaining limits and manual integration gate

The result is bound to the environment selected when the action begins. If that environment or identity changes, the operation stops; after writes begin the user receives partial/uncertain-outcome guidance and must inspect Dataverse before starting a new action. No live write integration test was run because this milestone explicitly prohibited Dataverse mutations. Before authorizing those tests, use a disposable organization and isolated `XRMTOOLS_HOME` to verify:

1. Expired delegated session: exercise plugin/package and web-resource registration, then each unregister entry point. Confirm the prompt occurs before the first remote lookup, cancellation sends no lookup, and a successful recovery keeps every read and write on the same environment and identity.
2. Binding invalidation: change environment, account or authentication revision between preflight and lookup, and between registration batches. Confirm a pre-dispatch rejection stops subsequent phases and never replays an uncertain write.
3. Partial completion: inject an authentication requirement or ambiguous response after a confirmed first batch. Confirm no automatic retry/rollback, no publish after an incomplete web-resource batch, and actionable partial-outcome guidance.
4. Application credentials and PAC: verify application credential failures do not offer delegated sign-in, and that the existing PAC login/session behavior remains independent.

These are proposed manual gates only; they were not executed against Dataverse.
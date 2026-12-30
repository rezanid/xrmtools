# Code generation G0: architecture and characterization

**Status:** architecture proposal for review; no production extraction is authorized by this document. Authentication M1-M5 are implemented; M6 is paused pending generation redesign. The committed-inventory proposal has been rejected in favor of self-identifying disposable generated C# and no committed bookkeeping. Remaining choices are listed under [Open decisions](#open-decisions). Evidence is from commit `227eb65f5e8bc931e96f4a0da7d9ba2a0ad7e3d3` on `feature/cli-v3-codegen`. Paths below are relative to the repository root.

## What exists

| Family | Entry point and inputs | Analysis, metadata and outputs |
| --- | --- | --- |
| Plugin, steps, images, dependency injection and Custom API implementation | `src/XrmTools/CodeGen/PluginCodeGenerator.cs`: VS Single-File Generator for C# declarations. `BaseCodeGeneratorWithSiteAsync` implements both classic synchronous and CPS asynchronous interfaces. | `CSharpXrmMetaDataService` gets a VS Roslyn `Document`, obtains its project compilation, parses assembly attributes and scans project documents. It finds plugin types and duplicate Custom API names project-wide, but renders the current document. It reads entity attributes and SDK-message descendants remotely, then renders a `.g.cs` with `Plugin.sbncs`. |
| Entities and global choices | `EntityCodeGenerator.cs`: C# assembly attributes or `.yml` input; registration advertises `.entity.yaml`, so actual YAML discovery/extension behavior needs a test, not an assumption. | Project assembly attributes determine declarations in this and other files. The repository fetches `RetrieveEntity` attributes, applies prefix replacement, filters fields and renders `Entity.sbncs`. In `GlobalOptionSetFile` mode it also writes a separate `GlobalOptionSets.cs` and adds it to the VS project. Each input can independently overwrite that shared file; its contents are not a project-wide transaction. |
| FetchXML | `FetchXml/CodeGen/FetchXmlCodeGenerator.cs`: `.fetch` buffer via a VS custom tool. | GuiLabs XML parsing removes document-level XML declarations/comments and namespaced root attributes, collects `fx.*` settings, builds raw/tokenized/defaulted query models, and renders `FetchXml.sbncs`. No metadata is required for this generator. It emits `.g.cs`. |
| SQL | `Sql/SqlCodeGenerator.cs`, registered by `XrmToolsPackage.cs`; `SqlCodeGenerationToggle.cs` manages the `.xsql` Custom Tool and output. | `.xsql` calls the VS SQL editor/backend planner, including metadata binding; other extensions take the local compiler path. `Render` is a native C# string/ Roslyn formatter, not Scriban. Failure reports a VS generator error and deliberately replaces old output with a failure comment. Preserve that safety intent, not necessarily that destructive mechanism. |
| Custom API clients and documentation | `CodeGen/CustomApi/CustomApiClientGenerator.cs`, `CustomApiOpenApiGenerator.cs`, `CustomApiSourceGenerator.cs`, Explorer commands and `CustomApiOpenApiRefactoringProvider.cs`; not all are Single-File Generators. | Source OpenAPI analyzes the selected class, with bound-table metadata where needed; Explorer reads deployed API, paged parameters/properties and relevant table metadata. Clients render embedded `.sbn` templates for plugin C#, TypeScript, HTTP and OData. OpenAPI JSON/YAML/HTML uses its own writers and source-schema reader; multi-API output coordinates multiple targets. Preserve explicit Explorer/refactoring operations as well as project generation; do not silently make every exported client a build input. |
| Attribute infrastructure | `src/XrmTools.Meta.Attributes.SourceGenerator/XrmToolsMetaAttributesGenerator.cs` and `MetaAttributesSourceGenerator.cs`, plus `src/Analyzers`. | Compiler-hosted incremental attribute source and analyzers remain. The generator emits resource-backed attribute definitions and conditionally `DependencyScope` when the SDK reference is present; `XrmToolsMetaAttributesUsePublicAccessibility` changes visibility. This is different from generating application code from remote metadata. |

### Semantic dependencies

`src/XrmTools/Helpers/FileHelper.cs` selects the first VS workspace document for a path; it does not construct an independent compilation. `CSharpXrmMetaDataService.cs` enumerates non-generated project documents, uses `Compilation.Assembly.GetAttributes()`, resolves partial symbols, detects nullability at each declaration, and considers other plugin/entity declarations. `CSharpXrmMetaParser.cs` reads plugin, step, image, Custom API, entity, solution, prefix, global-option-set, organization-context and collision attributes. `CSharpDependencyAnalyzer.cs` traverses constructors, inherited `[Dependency]` properties, implementations, providers and named/disposable dependencies across the compilation. Templates produce `DependencyScope<T>` usage. A change to an apparently unrelated service, referenced type, assembly attribute or conditional symbol can therefore affect another input.

Generated files must **remain in the compilation** used for analysis, even though they are not discovered as input declarations. `src/Testbed/Classic/ClassicPluginsCS13/Entities.cs` uses `BaseEntity<Attachment>` and `BaseEntity<Account>` where those types come from generated code; plugin partial classes and user code can similarly refer to generated members. Removing all generated syntax trees or requiring an error-free compilation before analysis creates a bootstrap failure. Conversely, retain neither stale generated attributes nor silently unresolved symbols as authoritative. Test missing output, cyclic type references, partial declarations, ambiguous attribute symbols, and newly added declarations explicitly.

### Rendering and compatibility

`TemplatePathFinder.cs` currently checks sibling `<input-stem>.sbncs`, configured VS setting, project `CodeGenTemplates`, solution `CodeGenTemplates`, then installed fallback. Global choices have no sibling candidate. Notably the FetchXML lookup uses `GlobalOptionSetsTemplateFilePathAsync` as its configured setting; characterize this existing behavior before deciding whether migration changes it. Missing configured paths are skipped; finding an installed plugin/entity fallback also clears an old setting. A CLI cannot depend on active VS project/solution or VS-only user settings; migration must show resolved paths and warn about nonportable settings instead of silently choosing a different template.

`Xrm/Generators/TemplatedCodeGenerator.cs` exposes `model`, `config`, `codegen_attribute`, FetchXML `settings`, imported `ScribanExtensions`, and cached Humanizer functions; its loop limit is 5,000. `FileTemplateLoader.cs` resolves includes relative to the selected template directory; many templates include attribute-type files dynamically. Custom API client templates have a separate strict-variable renderer and embedded resources. Capture custom extensions, includes, errors, model member names and precedence in compatibility fixtures before changing their contract. Existing template errors can become generated text; the new adapter should report diagnostics and not overwrite good output.

Templates use source namespace or VS-supplied default namespace, prefix replacement and `CodeGenNaming.ResolveEnclosingTypeNameCollisions` (`Value`, then numbered suffix); this is not a general collision algorithm. Choice enum names are derived from localized display labels (often LCID 1033), not just stable logical names. A global-choice name, emitted enum name, entity/member, namespace, user symbol or output path can collide after normalization. Detect and report all conflicting sources before publication; do not silently suffix public types. Respect project language version, nullable context per declaration, C# keywords, case sensitivity and `#nullable` directives. Preserve existing behavior for absent primitive Custom API values, which Dataverse supplies as CLR defaults.

Plugin/entity/FetchXML return UTF-8 bytes from the renderer, whose template whitespace controls line endings; global choices use `File.WriteAllText`. SQL explicitly honors `.editorconfig` `end_of_line`, otherwise a consistent existing output ending, otherwise CRLF, and writes UTF-8 without a BOM. Preserve existing bytes for adopted outputs initially; establish an explicit encoding/newline policy for new outputs rather than assuming all families behave like SQL. Default file names are `.g.cs`, but classic projects record exceptions, e.g. `Entities.Generated.cs` and `ContactGreetingPlugin1.g.cs`.

### Current dependencies and gaps

- The VSIX is .NET Framework 4.8 (`src/XrmTools/XrmTools.csproj`) and owns MEF, VS project APIs, Roslyn 4.14 references, Scriban 7.1, Humanizer, YamlDotNet, metadata models and templates. Its parsing and validation are coupled to `XrmTools.Meta`, `XrmTools.WebApi`, VS services and mutable model types. Directly referencing it from a modern CLI is not viable.
- The `net11.0` CLI references Connections and Runtime. Runtime source-links parts of Core and exposes a public operation-scoped metadata session; CLI still source-links some VSIX/Core code. `Program.cs` creates `CliComposition` before dispatch. Assembly references alone do not prove actual load behavior; verify real load events and publication payloads. Runtime's SQL compiler and SQL planning are not equivalent to the VS-specific output renderer.
- `EntityMetadataRepository.GetAsync(name)` directly calls `RetrieveEntity` on each invocation; it does **not** call the base repository cache. Plugin processing invokes it for steps, images and aggregated entities, so request count can exceed distinct entities. SDK-message descendant reads use `XrmRepository`'s process `MemoryCache`, scoped by base URL; that old cache does not have Runtime's operation/revision guarantees. `SdkMessageRepository` currently catches fetch failures and returns null. Do not copy silent failure into the new path.
- Runtime `DataverseMetadata.OpenSession` is revision/principal-bound and caches equivalent projections per operation, not persistently across sessions. Its existing projections and choice-option records are not a drop-in replacement for the legacy complete entity/attribute/option-set model or SDK message/request-field metadata. Audit every field consumed by templates, SDK message children, labels, global/local identity and serialization before extending the neutral Runtime boundary. Never return incomplete metadata as success. Reuse Connections authentication and binding; do not reuse VS URL-only caches as cross-identity truth.
- VS custom tools, `PhysicalFile`, hierarchy default namespace, MEF, `VisualStudioWorkspace`, project item metadata and settings are host dependencies. SDK projects use implicit `Compile` plus `Update`; classic projects explicitly `Include` generated files. The checked-in testbeds demonstrate both. SQL's toggle currently edits Custom Tool and nesting metadata, and may remove output on disable; that UX needs migration, not a second concurrent writer.

## Proposed architecture

Recommend **one new `XrmTools.CodeGeneration` assembly**, loaded only by generation/verification/backend generation requests, not a framework of small assemblies. It targets the backend runtime, owns project discovery/evaluation, Roslyn semantic analysis, neutral generation models, a generation planner, templates/renderers and artifact publication. It references Runtime/Connections through narrowly defined services; CLI and the already warm backend compose it on demand. VSIX remains an event/UI/project-system adapter and communicates through the existing versioned backend transport. Keep VS 4.8 from loading this assembly. Registration can remain where it is until separately migrated; avoid making CodeGeneration depend on VS registration.

The recommended initial reference graph is `CLI/backend -> CodeGeneration -> Runtime -> Connections`, with CLI/backend also directly referencing Runtime/Connections as today. Move or source-link only the necessary model/parser pieces after inspecting their complete transitive dependencies; do not assume the present VS metadata models can be referenced without dragging in VS, WebApi or older framework assemblies. A direct static CLI project reference is acceptable **only if measured** to leave Roslyn, MSBuild and Scriban unloaded for ordinary commands and the packaging/publish closure works. Prefer a lazily reached feature factory/no-inlining dispatch; if loader measurements disprove isolation, use a small explicitly loaded feature assembly with an agreed typed contract. Avoid reflection/plugin infrastructure preemptively. Test `--help`, `--version`, SQL/query and backend startup, and first generation separately; inspect loaded assemblies, not just package references.

Separate `ProjectContext -> DeclarationModel -> MetadataRequirements -> GenerationModel -> Renderer -> ArtifactPlan -> Publisher`. Scriban gets a compatibility adapter exposing its existing model shape and helpers; native emitters can later consume the stable generation model. SQL retains its native renderer. Render in memory or temporary files; no renderer writes project files or changes VS state. Metadata and template inputs, configuration and source snapshot are explicit, not global mutable `Generator.Config`.

### Compilation context: practical alternatives

| Approach | Benefits | Failure modes and decision |
| --- | --- | --- |
| **MSBuildWorkspace with design-time evaluation** | Resolves evaluated `Compile`, references, project references, analyzers, additional files, parse options and generated source in a Roslyn workspace, on CLI and backend without VS UI. | Preferred G1 spike, **not yet validated** for all testbeds. Requires a compatible installed SDK/MSBuild and targeting packs, restored assets, correct toolset selection and design-time build behavior; classic .NET Framework projects may require Windows/VS Build Tools and imports. Evaluation/design-time targets can execute project-authored code: operate only on trusted projects, never promise sandboxing. Do not restore or execute arbitrary build targets implicitly as a recovery. |
| Evaluated compiler command line/design-time MSBuild `Csc` inputs, then `AdhocWorkspace` | Explicit reproducible inputs and control over compiler/generator execution; potentially cheaper warm incremental analysis. | Must correctly reconstruct project references, transitive assemblies, generated `AssemblyInfo`, editorconfig, analyzer config, additional files, defines, aliases, nullable/langversion and generators. SDK/classic/multi-target parity is a significant maintenance obligation. Prototype only if Workspace fails or measurements justify it. |
| Manual XML/glob parsing or VS workspace serialization | Cheap or accurate only within a narrow environment. | XML misses imports, conditions, globs and references; VS serialization makes CLI dependent on VS/version and stale unsaved state. Neither is the independent authoritative default. |

Resolve a specific project, `Configuration`, `Platform` and target framework; reject ambiguity and report evaluation diagnostics, unresolved references and unsupported toolsets. Load existing generated sources as compilation inputs; exclude them only from declaration discovery. Obtain compiler-generated attribute sources either from the workspace's actual generated documents or run the **actual configured** generators with the compilation, parse options, analyzer config and additional files. Verify what the chosen MSBuildWorkspace version really does; do not inject duplicate hand-written attribute stubs, run arbitrary analyzers gratuitously, or assume emitted files exist on disk. Cross-target source generators may be nondeterministic or execute third-party code; require trusted project context. Classify blocking semantic errors relevant to declarations/dependencies, and expose unrelated diagnostics without pretending an incomplete model is complete. Compare CLI and VS symbols/models on classic and SDK fixtures, including conditional compilation and project references.

### Host contracts and call flow

Illustrative internal shapes, not a committed public API:

```csharp
ProjectRequest(projectPath, configuration, targetFramework, inputs, mode);
ProjectSnapshot(projectIdentity, compilation, documents, options, diagnostics);
GenerationPlan(inputs, metadataRequirements, outputs, ownership, diagnostics);
GenerationResult(changedOutputs, unchangedOutputs, diagnostics);
```

1. CLI `code generate` or a VS save/project event selects an opted-in project and immutable saved-file snapshot. VS sends the same project/configuration identity to the warm backend. No VS object crosses the protocol.
2. Load or reuse the evaluated context, discover declarations and affected project-wide dependencies, then resolve all output names and collisions. A request for one input still includes other declarations required for a shared output.
3. If the locally recomputed semantic fingerprint matches the header of each locally expected recognized output, skip metadata and rendering for that group. Otherwise resolve the environment/identity and obtain required metadata through a revision-aware Runtime session or an explicitly selected compatible snapshot. A metadata cache miss with no silent credentials is an actionable failure, not a prompt.
4. Render affected artifacts, add host-owned headers, recheck source/configuration/environment state and publish. Return diagnostics and changed paths. VS updates nesting/project items as needed and ignores its own generated-file events.
5. CLI verification is read-only and offline by default. It compares recognized headers with the local project state and locally predictable outputs. It cannot certify output contents, remote schema freshness or all metadata-dependent outputs. Template and remote metadata changes require explicit regeneration.

### Project discovery, settings and commands

Candidate CLI syntax follows the Phase 2A `resource action` vocabulary:

```text
xrmtools code generate --project MyPlugins.csproj [-e dev]
xrmtools code generate --project MyPlugins.csproj --input Plugin1.cs
xrmtools code verify --project MyPlugins.csproj
xrmtools code migrate --project MyPlugins.csproj --dry-run
xrmtools code migrate --project MyPlugins.csproj
xrmtools code generate --project MyPlugins.csproj --refresh-metadata
```

`--input` limits affected primary artifacts, not shared project analysis. Explicit regeneration refreshes required remote metadata for affected groups unless an offline snapshot is explicitly selected; `--refresh-metadata` is a candidate for an explicit broader refresh. Ordinary automatic source-change generation may use a compatible local cache or silently fetch missing metadata. `code verify` never connects or changes files. `code watch` is deferred until CLI use warrants it; VS uses its existing backend, not a second daemon. Exact switches, snapshot support and broader refresh semantics remain open. Help and JSON diagnostics must remain discoverable offline; use the existing error/exit contract.

Prefer evaluated MSBuild properties for generation configuration. `Directory.Build.props` can supply shared defaults and a project can override them using normal MSBuild import and evaluation order. Existing projects default off; new Xrm Tools project templates set the opt-in property. This is illustrative, not implemented:

```xml
<!-- Directory.Build.props -->
<Project>
  <PropertyGroup>
    <XrmToolsGenerate>false</XrmToolsGenerate>
  </PropertyGroup>
</Project>
```

```xml
<!-- Project file: overrides the inherited default -->
<PropertyGroup>
  <XrmToolsGenerate>true</XrmToolsGenerate>
</PropertyGroup>
```

Preserve existing assembly and source attributes as declaration and generation inputs. Properties configure project-wide behavior; they do not replace per-declaration attributes. No per-file configuration is required. A small committed configuration file remains permissible if a concrete need arises, but generated inventories and bookkeeping files must not be committed. Phase 2A's `xrmtools.json` is a **separate, not-yet-implemented** repository environment-binding design: do not put generation settings in it, or assume its resolution has already shipped.

Discover C# declarations from evaluated `Compile` items and query inputs from evaluated project items. Discover existing generated C# separately by scanning the project directory for recognized headers, including files no longer listed by a classic project; see below. New primary output is `<input-stem>.g.cs` alongside its input, with VS nesting where supported. Use standard naming/project-system nesting for SDK projects without requiring persistent per-file metadata; verify actual VS support. SDK globbing must not add duplicates; classic `Compile Include` and `DependentUpon` updates must be minimal. A recognized legacy-named output can remain in place after migration without a per-file setting. Reject ambiguous mappings, paths outside the project boundary and target-framework conflicts. Multi-target projects either prove identical artifacts or require separate configured output locations; never let one target silently overwrite another. Shared global choices are one project-owned artifact built from the **union** of relevant inputs, not last-writer-wins.

### Incrementality, ownership and recovery

Generated C# is disposable tool-owned output: developers customize declarations, partial classes and templates instead. Manual changes to generated files are unsupported and may be overwritten or removed. **No generated inventory, bookkeeping file or output-content checksum is committed.** A generated file with a valid Xrm Tools header and matching project identity is recognized as tool-owned even if its body was edited. An unrecognized file is never overwritten or deleted. The marker is an ownership convention, not a security boundary or proof against a deliberately forged header.

The host adds the header **after** rendering, independently of Scriban or SQL renderer output. For example:

```csharp
// <auto-generated />
// xrmtools: {"v":1,"project":"SdkPluginsCS10.csproj","source":"Plugin1.cs","kind":"plugin","fingerprint":"sha256:<local-semantic-digest>"}
```

`project` identifies the project file within its directory; `source` is a normalized project-relative input path. A shared artifact uses a reserved project source identity and `kind`, for example `source:"@project", kind:"global-option-sets"`. The digest above is an illustrative **input** fingerprint, not a checksum of the generated body. Define a canonical, deterministic encoding of fields and paths; no timestamps, credentials or absolute machine paths. The header/fingerprint version permits future changes. A well-formed header with a reserved unknown fingerprint can identify an explicitly adopted legacy output, but cannot establish freshness. Missing, invalid or unsupported headers do not identify an output as owned; report a conflict rather than overwrite it. Manual body edits preserving the header are neither detected nor protected.

The local fingerprint captures generation-relevant source semantics, project settings, conditional compilation, relevant references and cross-document dependencies, including the project-wide contributions to shared output. It does not depend on remote metadata or template/include contents: changes to those require explicit regeneration and cannot be established by this offline check. If a fingerprint algorithm or required semantic state is unavailable, report unknown rather than claim freshness. Source analysis still includes generated types where needed; G1 must test a stable fingerprint when the output participates in binding, without an endless regeneration loop.

`obj\xrmtools\` is a disposable, untracked optimization for project/model state and repeated analysis, scoped by project and configuration. Cache loss must not alter ownership or verification results. Validate cached analysis against relevant actual inputs and options, not timestamps alone; recompute when uncertain. Clearing the cache can make a metadata-dependent regeneration require a silent metadata fetch or explicit snapshot, but must never turn missing data into a successful result. Credentials, live metadata digests, output checksums and a template dependency graph are not needed in generated bookkeeping.

#### Discovery, generation and cleanup

1. Evaluate the project and discover current input declarations and query items. Separately scan C# files under the project directory for the host header, including classic files no longer present in evaluated `Compile` items. Exclude `obj`, `bin`, `.git` and nested project directories; do not traverse outside the project or follow directory links outside it. Read headers rather than relying on `.g.cs` suffixes, because existing files include `Entities.Generated.cs` and `GlobalOptionSets.cs`. If multiple projects or files claim the same output/group, report ambiguity and preserve the files.
2. Derive primary outputs deterministically next to their inputs; use a single project-level `GlobalOptionSets.g.cs` for shared choices. When global-choice generation is enabled, emit that recognized file even if it contains no choices, so its existence is locally predictable. If one input produces multiple families, use deterministic family-qualified names such as `Declarations.plugin.g.cs` and `Declarations.entity.g.cs`, rather than having both write `Declarations.g.cs`; check all resulting paths for collisions. A known legacy output can retain its name after migration. Other output names should be determinable from inputs and project configuration where possible. VS nests primary files under their input; a project-level shared file has no single parent.
3. Check expected files and fingerprints. Matching headers mean **locally current**, not that output bodies are unmodified or that remote metadata and templates are current. If a locally predictable file is absent, report it missing; generate it when requested. A file with an absent or foreign header at an expected path is a conflict. When the metadata-dependent output set cannot be derived locally, report the completeness as unknown rather than inventing a missing or current result.
4. On generation, render the full affected plan, including shared outputs. A normal explicit regeneration forces the requested outputs even when fingerprints match, so template/metadata changes can be picked up; an automatic source-change run can skip unchanged groups. Replace recognized outputs without comparing their content. For moved/renamed/deleted inputs, remove recognized obsolete files only after successful project-wide discovery and a complete affected plan establish that no current group needs them. On incomplete analysis or ambiguous ownership, preserve and report. Never clean unrelated files, even if they have a `.g.cs` suffix.
5. Serialize participating CLI/backend generation per project; stage outputs and use atomic per-file replacement where supported. Recheck the input snapshot and header before writing/deleting. Use exclusive creation for a previously absent path and fail if an unrecognized file appeared; preserve a file whose identity changed during the operation. For classic projects, add/remove the corresponding explicit `Compile Include` and nesting only when the relevant project item can be identified safely; otherwise report a conflict. SDK projects retain implicit inclusion without duplicate items.

Moving an entire project directory preserves relative identities when the project filename stays the same. A project-file rename changes the header identity; treat old headers as unrecognized until an explicit migration, rather than guessing ownership. Source renames within the project are handled as a new input and an obsolete recognized output. Do not silently search outside the project for outputs moved elsewhere.

The project lock does not control editors or Git. Manual edits to recognized generated files may be lost by design; nevertheless, an unrecognized file must not knowingly be replaced. Recheck ownership at publication and use suitable platform file operations to avoid acting on a different file than the one identified; if that cannot be established, preserve it and report a conflict. No content-hash-based compare-and-swap, durable journal or second permanent process is required.

Multi-file publication is not atomic. A failure before writing preserves prior output; interruption during publication may leave a mixture. Locally changed fingerprints or missing predictable files expose some partial runs; a metadata-only regeneration can leave a mixture with identical local fingerprints and cannot always be detected offline. Explicit regeneration repairs recognized outputs when metadata is available. The tool reports partial failure when observed; it must not claim universal crash detection. Non-C# client and OpenAPI exports remain explicit operations and need not support these C# ownership, verification or cleanup guarantees.

#### Existing family constraints

- **Plugin/entity:** existing custom tools render files without this header and obtain per-document models via VS; migration must insert headers after rendering and use project-wide analysis. Existing `GlobalOptionSets.cs` is a direct secondary write and must become the one project-level output. Current templates do not need modification.
- **FetchXML/SQL:** FetchXML can use the same host header around its Scriban output. SQL already emits `// <auto-generated />` but not source/project identity or a semantic fingerprint; the host must add them without duplicating or invalidating the marker. SQL's current failure-comment replacement must become an explicit diagnostic that does not masquerade as a successful generated result.
- **Classic/SDK:** classic explicit includes, existing `LastGenOutput` names and `DependentUpon` need migration; SDK implicit items need no Custom Tool and must avoid duplicate includes. Discovery must see recognized files even after a classic item is removed. Existing unmarked files are not automatically owned merely because VS lists them.
- **Custom API:** plugin implementation C# follows the plugin output lifecycle. Explorer C#/TypeScript/HTTP/OData clients and source/deployed OpenAPI are explicit exports with different inputs and destinations; do not apply project cleanup to them merely because they are generated. No identical guarantee is required for their non-C# files.

### Save/build coordination and the offline tradeoff

VS should subscribe to supported saved-document and project/solution change events, coalesce bursts per project and cancel/supersede older work. Include project-wide semantic changes, not just files previously tagged with Custom Tools. Snapshot and recheck saved disk versions before publication; avoid buffer/disk mixtures. VS publishes generated outputs through the backend, then refreshes hierarchy/project items; generated-output events are ignored by identity/ownership, not a blanket `.g.cs` assumption. Build-start integration can await a queued in-process/backend job with cancellation and a bounded timeout, then report a stale diagnostic; test actual supported classic and CPS event semantics. External editor changes are observed at the next supported project reload/build/explicit CLI invocation. No permanent watcher is required for the initial VS experience.

There is an unavoidable tradeoff: a clean checkout with no CLI and no network cannot run a semantic freshness check implemented by that CLI, and ordinary MSBuild timestamps cannot reliably detect all semantic dependencies. **Compile checked-in C# by default, even with no CLI or Dataverse.** With the CLI installed, `code verify` reports local semantic freshness and any unknown metadata-dependent completeness; it cannot detect body edits under a valid header. Opt-in CI/build integration can require the locally verifiable checks and provide a regeneration command. A lightweight built-in MSBuild existence check for declared artifacts can be explored, but it must not claim semantic freshness or require tool installation. A build may race a save outside supported host coordination. Offline automatic regeneration of metadata-dependent artifacts is impossible without an appropriate local cache/snapshot; on a miss, keep outputs, report that regeneration is required, and never authenticate interactively.

### Authentication, metadata and snapshots

Use the existing environment-selection and authentication infrastructure, resolving the target once and pinning the operation's profile ID, auth revision and principal. Phase 2A's repository binding is planned but not yet implemented; when delivered it remains a separate environment-resolution concern, not generation configuration. Until then, generation must use the environment-resolution capabilities actually implemented, without implying `xrmtools.json` is honored. Switching environments does not prove that already generated output matches the new environment: explicitly regenerate to refresh it. Automatic saves/build integration are silent only; on sign-in-required, show a non-modal actionable notification and let the user explicitly sign in. Explicit CLI generation also follows the approved ordinary-command silent policy. Cancel and discard staged output on identity/environment change; do not replay a possibly different request. Treat metadata reads as reads, not authorization for unrelated deployment.

Snapshots are optional input for offline regeneration, not an additional required Git artifact. A local persistent cache, if introduced, must have explicit identity/organization/language/version scoping, freshness policy and invalidation; Runtime's existing operation cache alone does not provide it. Design snapshots as independently versioned, explicitly selected data with organization identity and completeness, no tokens or credentials. Verify missing required metadata produces a clear error rather than synthesizing defaults. Explicit refresh should obtain one consistent logical metadata view as far as the service permits; if Dataverse changes mid-operation, document that no server transaction is guaranteed.

## Characterization baseline

These are **checked-in historical outputs**, not proven reproducible golden renderings: their Dataverse metadata, template version, user settings and VS default namespace were not captured. They are useful byte-level migration references, not proof that a fresh renderer should reproduce them. No testbed file or Dataverse record was modified. Hashes below are SHA-256 of the current Windows working-tree bytes, without normalization; all listed files are UTF-8 without BOM and have CRLF only. Git checkout line-ending settings can change these hashes.

| `src/Testbed/` file | Bytes | SHA-256 |
| --- | ---: | --- |
| `Classic/ClassicPluginsCS13/AccountGreetingPlugin.g.cs` | 6,367 | `dea515f3864f658349e317cb2de0afd35151cf99b43a0c0311e90037aeb84191` |
| `Classic/ClassicPluginsCS13/EchoApi.g.cs` | 15,365 | `332ec463f9bbbad16af500539bea94d8c46e4635c5883bc1f5a2e698ba9238e9` |
| `Classic/ClassicPluginsCS13/Entities.Generated.cs` | 91,473 | `e1041d53540c841cec0273ff4017c1cf65e665076fe46eb5a7c6f593364edaf1` |
| `Classic/ClassicPluginsCS13/GlobalOptionSets.cs` | 466 | `f8462dd4c75f71634c5b5f40d272dab5f5ed2b6706ccda90b19d7870b46c23d5` |
| `Classic/ClassicPluginsCS13/Queries/AllAccounts.g.cs` | 533 | `2f28b2e3bfc52e82d4f244fc579daf0af2551e1ef6b3730cdd93b3a7319eab95` |
| `SdkStyle/SdkPluginsCS10/Plugin1.g.cs` | 4,322 | `ed8807b4efd4f870717daa107641b08e214970a879eb547a87e48fdd8bdb56bf` |
| `SdkStyle/SdkPluginsCS10/Entities.g.cs` | 83,983 | `2ae1481ec37b089a4050df516cfe7f16b2ebe939fb313a220f258451f8fd83e7` |
| `SdkStyle/SdkPluginsCS10/Queries/Fetch1.g.cs` | 613 | `de48a9d03d85f2ad1b722cf11ddd3e8a7d7ecd112e6444771807133e524f524e` |

Reproduce byte hashes from this commit with `Get-FileHash -Algorithm SHA256 <path>`; record Git attributes and checkout settings when comparing. The classic C# 7.3 and 13 projects and SDK C# 10 project exercise different language/project systems. The classic C# 13 source demonstrates a generated-type bootstrap dependency; the SDK FetchXML example has templated parameters. The historical outputs have not been independently compiled or regenerated in G0.

Existing focused coverage includes `src/Tests/XrmTools.Tests/FetchXml/FetchXmlCodeGeneratorTests.cs` (cleaned model and an exact synthetic `single|single` custom-template output), `Sql/SqlCodeGeneratorTests.cs` (generated SQL behavior and nullable on/off), parser/dependency analyzer tests, and `CodeGen/CustomApi/*` (including paged multi-API requests and table reuse). These are not a full end-to-end project generation golden suite. An isolated copy of the prebuilt Release .NET Framework test runner ran the FetchXML, SQL and `MultiApiGeneratorTests` classes: **70 passed, 0 failed**, with isolated `XRMTOOLS_HOME` and temp directories. Its correspondence to HEAD was not established; this is characterization of that binary, not a fresh source build.

G1 must capture offline synthetic metadata and deterministic template inputs and compare actual byte outputs for plugin with dependencies/steps/images, entity/global choices across multiple inputs, Custom API primitives and nullable modes, FetchXML settings/includes, SQL parameterized output, and custom templates. Compile these with classic 7.3/13 and SDK 10 contexts where applicable. Include failures, namespace collisions, encodings, line endings, compiler-generated attributes and missing generated types. Record intentional differences instead of updating historical fixtures blindly.

### Measurements and reproducibility

**Measured in G0:** Windows 11 ARM64 build 26300, SDK 11.0.101/runtime 11.0.1. Twelve sequential new `dotnet` processes ran an **existing prebuilt** `src/XrmTools.Cli/Cli/bin/Release/net11.0/xrmtools.dll --version` with a fresh isolated `XRMTOOLS_HOME`; elapsed wall time included process startup and stdout capture. Samples in milliseconds: 75.23, 53.25, 52.45, 53.27, 55.63, 53.90, 51.61, 50.05, 49.92, 50.61, 51.08, 50.60; median 52.03, max 75.23. This is cold **process**, not cold OS filesystem cache, and the binary's correspondence to HEAD was not established. Binary SHA-256: `a41cc3cd918e4ed4b224ce46589e53218557348224250b75b2669d40c71e3dbe`. No network or interactive sign-in was used. Reproduce using the same binary and a new isolated home; compare a freshly built matching baseline before using this as a regression budget.

For example, from the repository root in a disposable PowerShell session, with the same prebuilt binary:

```powershell
$scratch = Join-Path ([IO.Path]::GetTempPath()) ("xrmtools-g0-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $scratch | Out-Null
$env:XRMTOOLS_HOME = Join-Path $scratch 'home'
New-Item -ItemType Directory -Path $env:XRMTOOLS_HOME | Out-Null
$dll = (Resolve-Path 'src\XrmTools.Cli\Cli\bin\Release\net11.0\xrmtools.dll').Path
Get-FileHash $dll -Algorithm SHA256
1..12 | ForEach-Object {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    $result = & dotnet $dll --version
    $timer.Stop()
    if ($LASTEXITCODE -ne 0) { throw "CLI failed: $result" }
    $timer.Elapsed.TotalMilliseconds
}
```

For the offline test run, copy `src\Tests\XrmTools.Tests\bin\Release\net48` to an isolated directory, set `XRMTOOLS_HOME`, `TEMP` and `TMP` to isolated directories, and run the copied `XrmTools.Tests.exe` with `-class XrmTools.Tests.FetchXml.FetchXmlCodeGeneratorTests -class XrmTools.Tests.Sql.SqlCodeGeneratorTests -class XrmTools.Tests.CodeGen.CustomApi.MultiApiGeneratorTests`. Prebuilt binaries must already be present; this does not restore packages.

**Not measured in G0:** project loading, semantic analysis, generation-specific remote request counts, Scriban/native rendering time or allocations, single-input/project generation, unchanged processing, and installed VS save/build behavior. The request-count statements above are code-path observations, not measurements. Prior synthetic Runtime projection measurements and exact fixture request counts are in [Phase 1H](phase-1h.md) and [1H.1](phase-1h-1.md); they are not code-generation benchmarks. No throughput estimates are presented as measurements.

G1 should build a reproducible offline harness from isolated copies of both testbeds with deterministic synthetic metadata and a counting sender. Measure Release cold process and warm backend separately: evaluation/reference resolution, first and repeated semantic analysis, metadata requests and cache hits, per-family render time/allocated bytes, publication, one-input versus full project, and unchanged input. Record exact SDK/toolset, fixture sizes, configuration, warmups, distributions and allocations. Assert request counts, output bytes and no I/O/network for unchanged verified inputs rather than relying solely on timing. Do not benchmark with live profiles, caches, testbed outputs or Dataverse. Set numeric p50/p95 budgets after matched baseline runs; avoid invented thresholds.

### Release acceptance criteria

- Before migration, reproduce approved synthetic golden bytes and compile the relevant fixtures in nullable enabled/disabled modes and supported language versions; test actual attribute-generator output and generated-type bootstrap.
- For an automatic repeat with unchanged semantic inputs and matching recognized headers, issue **zero metadata requests, zero renders and zero generated-file writes**. Explicit regeneration deliberately renders again and refreshes required metadata. For changed inputs, request each normalized metadata requirement at most once per operation, with explicit exceptions measured and justified. Render only affected artifacts plus required shared outputs.
- Query/ordinary CLI startup must not load generation-only Roslyn, Scriban or MSBuild assemblies; measure matched Release binaries, payload size and cold/warm distributions and explain reproducible regressions before release.
- Clean checkout compiles without CLI or connectivity; with the CLI installed, offline `code verify` checks recognizable output headers, locally predictable missing files and local semantic fingerprints. It reports unknown metadata-dependent completeness and cannot detect manual body edits, every interrupted metadata-only run, or live metadata/template changes. Deleting the `obj` cache must not change verification conclusions.
- Concurrency/fault tests cover simultaneous CLI and VS generation, file saves during render, build overlap, environment changes, cancellation and interruption at publish boundaries. Recognized generated files may be overwritten or removed; unrecognized files must be preserved. Test real classic and CPS integrations before retiring their tools.

## Migration and independently deliverable milestones

Migration starts with discovery/dry run, not bulk edits. Identify each existing Xrm Tools Custom Tool by its exact registered name and item metadata; show input, existing `LastGenOutput`, nesting, template resolution and classic compile inclusion. Historical files lack the new ownership header: require explicit reviewed adoption or successful regeneration at each proposed path; do not infer ownership solely from a filename or project metadata. An explicitly adopted file can receive an unknown-fingerprint header until regenerated; do not claim its historical contents are fresh. Adoption makes the file tool-owned and subject to replacement and cleanup. Do not remove unrelated Custom Tools. Once new output is generated or explicitly adopted, remove only Xrm Tools `Generator` metadata, preserve `DependentUpon` where supported, keep classic `Compile Include`, and switch the SQL toggle to project configuration. Never leave old and new writers enabled together. Provide an actionable rollback plan that does not delete generated files. Existing projects opt in; new project templates opt in by default. Removal of VS registrations follows a compatibility window and actual migrated classic/CPS tests.

| Milestone | Independently reviewable result and gate |
| --- | --- |
| **G1 — characterization and context spike** | Synthetic golden fixtures, counting metadata, baseline benchmark harness, and CLI-vs-VS compilation-context experiment for classic/SDK. No change to production behavior. Prove generator-produced attributes and bootstrap; decide toolset support and finalize budgets. |
| **G2 — core and offline families** | Introduce the approved lazy CodeGeneration boundary, project context, diagnostic/result contracts and offline FetchXML plus SQL rendering/planning where metadata is not needed. Preserve existing VS paths until parity is proven; verify normal startup isolation. |
| **G3 — metadata and plugin/entity models** | Add complete Runtime metadata requirements and revision-bound adapters, neutral models, plugin/entity/DI and global-choice planning with synthetic parity tests. Feature remains opt-in; explicit generation works without VS. |
| **G4 — project orchestration and safe artifacts** | CLI project/single-input generation, host-owned C# headers, project-wide discovery, collision checks, automatic cleanup of identified obsolete outputs, atomic per-file writes and conservative interruption recovery; migrate classic and SDK fixtures in isolated copies. Preserve unrecognized files. |
| **G5 — offline verification and automation** | Offline semantic verification and optional CI/build integration; clear missing-CLI and unavailable-metadata behavior. Exercise stale/deleted outputs, the intentional inability to detect edited bodies, and clean offline builds. |
| **G6 — VS event integration and migration** | Warm-backend save/project/build coordination, notifications, project UI and reviewed Custom Tool migration for classic and CPS. No interactive authentication on automatic paths. Retire registrations only after the migration compatibility gate. |
| **G7 — Custom API and completion** | Move source/deployed API client and OpenAPI flows behind shared services, preserve explicit Explorer/refactoring UX and multi-output behavior; deliver opt-in snapshot/refresh only if approved and justified. Assess a later CLI watch separately. Complete end-to-end parity and performance gates. |

Each milestone may ship only its stated scope; prerequisites are G1 before G2/G3, G2+G3 before G4, G4 before G5/G6, and G1 plus whichever shared components G7 consumes before G7. G5 and G6 can proceed independently after G4. Ordering does not authorize implementation before review.

## Open decisions

1. Finalize header field encoding, locally predictable multi-output naming and behavior for ambiguous overlapping projects after the context spike. The header-based, no-inventory ownership direction is decided.
2. Decide the CLI verification result/exit behavior when locally known outputs are current but metadata-dependent completeness is unknown; never report complete verification in that case.
3. Confirm the candidate `code generate`, `code verify` and `code migrate` syntax and whether a broader `--refresh-metadata` option is necessary. Affected-group explicit regeneration refreshes required remote metadata unless a snapshot is selected.
4. Decide how reviewed adoption of legacy unmarked outputs is presented and the classic migration/compatibility window. Adoption must not assert historical freshness.
5. Confirm whether G7 includes all deployed Custom API/OpenAPI and multi-API flows in the first release, or whether those explicit VS features may remain on their current path temporarily. Confirm supported OS/toolset matrix, multi-target output policy and performance budgets after the spike.

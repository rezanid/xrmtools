# Phase 2B.2A — Full solution build and VSIX package verification

Status: complete (uncommitted, awaiting review).

## Goal

Restore reliable, repeatable verification of the whole Xrm Tools product, not just the CLI. That means:

- Full Release solution build.
- Solution and CLI tests.
- The real `XrmTools.vsix` package.
- Archive inspection.
- Both bundled CLI payloads (`win-x64`, `win-arm64`) and their smoke tests.

## Root cause

Previous milestones saw two related failures when building the VSIX:

- CS0433 duplicate EnvDTE types (documented in `phase-1g.md`).
- CS0234/CS0246 missing EnvDTE/TemplateWizard types.

Both were reproduced and traced to **two independent causes**.

### 1. Toolchain selection (environment, not the project)

`src/Templates/XrmTools.WebResourceProjectTemplate` is a legacy (non-SDK) .NET Framework project. It referenced `EnvDTE`, `Microsoft.VisualStudio.Interop` and `Microsoft.VisualStudio.TemplateWizardInterface` as bare `<Reference>`s, so MSBuild resolved them via `AssemblyFolders`/`{TargetFrameworkDirectory}` from whatever toolchain ran the build.

Each toolchain behaved differently:

- **VS 2022 / VS 2026 IDE MSBuild** finds the assemblies in `Common7\IDE\PublicAssemblies`, so the project compiles.
- **VS 2026 Build Tools** has no `Common7\IDE\PublicAssemblies`. Only the machine-wide legacy `C:\Program Files (x86)\Common Files\Microsoft Shared\MSEnv\PublicAssemblies\EnvDTE.dll` (version 8.0) resolves.
  - Without Interop, the build fails with CS0234/CS0246.
  - Mixed with a modern `Microsoft.VisualStudio.Interop` (17+/18, which embeds the EnvDTE types), it produces the CS0433 duplicate-type error recorded in Phase 1G.

Earlier agents built with the Build Tools MSBuild plus `MSBuildSDKsPath` overrides. They hit this resolution difference and mistook it for a project-wide EnvDTE conflict.

Two further toolchain constraints affect the full solution, independently of the wizard. Both were reproduced this phase:

| Toolchain | Full solution result | Cause |
| --- | --- | --- |
| VS 2026 Enterprise 18.14 / Insiders 18.13 | Succeeds | MSBuild 18 + `Microsoft.DotNet.MSBuildSdkResolver` + .NET 11 SDK |
| VS 2026 Build Tools 18.13 (as installed here) | MSB4236 `Microsoft.NET.Sdk` not found | Installation lacks component `Microsoft.NetCore.Component.SDK`, so `MSBuild\Current\Bin\SdkResolvers\Microsoft.DotNet.MSBuildSdkResolver` is absent |
| VS 2022 Enterprise 17.14 | NETSDK1045 (cannot target net10.0) | MSBuild 17.14 resolves at most the .NET 9.0.3xx SDK; the solution's net10.0/net11.0 projects need MSBuild 18 |

So building the solution requires **Visual Studio 2026 (MSBuild 18.0+) with the .NET SDK component**. VS 2022 remains a supported *install target* (`[17.14,)`) but cannot *build* this repository. CI's `windows-latest` image already provides a suitable toolchain, so CI is unaffected.

### 2. Genuine project bug: wizard bound to the build machine's VS version

Because the references were bare, a wizard built on VS 2026 referenced `Microsoft.VisualStudio.TemplateWizardInterface` and `Microsoft.VisualStudio.Interop` **18.0.0.0**.

The VSIX manifest declares `InstallationTarget [17.14,)`. In Visual Studio 2022 17.14, which ships 17.0.0.0 contracts with no binding redirect to 18.0, the project-template wizard would fail to load. CI (now VS 2026 based) would ship that broken wizard silently.

## Fix

`XrmTools.WebResourceProjectTemplate.csproj` now compiles against the minimum supported contracts from NuGet instead of the build machine's IDE:

```xml
<PackageReference Include="EnvDTE" Version="17.14.40260" ExcludeAssets="runtime" />
<PackageReference Include="Microsoft.VisualStudio.TemplateWizardInterface" Version="17.10.40170" ExcludeAssets="runtime" />
```

- Both packages and versions are already part of the VSIX project's restore graph (`Microsoft.VisualStudio.SDK` 17.14.40265). No new dependency or upgrade is introduced.
- `ExcludeAssets="runtime"` keeps IDE-owned assemblies out of the wizard output and out of the VSIX. Visual Studio supplies them at runtime.
- The wizard now references `EnvDTE`, `Microsoft.VisualStudio.Interop` and `Microsoft.VisualStudio.TemplateWizardInterface` **17.0.0.0**, which load in VS 17.14+ and in VS 18 through its standard binding redirects. The result is identical whichever VS 2022/2026 MSBuild compiles the project.
- No warnings or errors were suppressed. Release signing is unchanged.

## Signing hazard found during investigation

The wizard is signed with `src\key.snk` when present (git-ignored; CI materializes it from the `STRONG_NAME_KEY_BASE64` secret). Otherwise it is **delay-signed** with `key.public.snk`.

Simulating an absent key (`-p:PrivateStrongNameKeyFile=<nonexistent>`; the real key was not touched) showed that the build *still produces a VSIX*, but the wizard is delay-signed, so Visual Studio cannot load it. Packaging gives no signal.

The verifier therefore:

- Requires `src\key.snk` for build runs.
- Checks the packaged wizard's public key token `26be58bdab7122ab`.
- Checks the PE `StrongNameSigned` CorFlag, so `sn.exe` is not needed.

The build behaviour itself was left unchanged (release signing must not be altered). Contributors without the key can still use CI's validation build (`-p:GeneratePkgDefFile=false -p:CreateVsixContainer=false`).

## Repeatable verification: `tools/Verify-XrmTools.ps1`

The script mirrors CI's `ci-vsix.yml` and `release-vsix.yml` (signed packaging job) locally. It reuses `src/XrmTools.Cli/Test-Payload.ps1` and the solution's existing `IncludeCliInVsix.targets` payload staging.

| Stage | What it does |
| --- | --- |
| Prerequisites | Windows only. MSBuild is located via `vswhere -version [18.0, -requires Microsoft.Component.MSBuild Microsoft.NetCore.Component.SDK`, preferring the native `arm64` bin on ARM64, or taken from `-MSBuildPath`. It then checks for MSBuild 18.0+, the .NET SDK resolver, the .NET SDK pinned by `src/XrmTools.Cli/global.json`, the .NET Framework 4.8 targeting pack and `src\key.snk`. Each failure names the exact missing component. |
| Build | `MSBuild src\XrmTools.slnx -restore -p:Configuration=Release -bl:<out>\solution.binlog`. This is CI's signed packaging build; it also publishes both CLI payloads into the VSIX. |
| Tests | `dotnet test --no-build -c Release` for every project under `src/Tests` that references `Microsoft.NET.Test.Sdk` (Core, Meta.Xsd, VSIX, Web API), with TRX output like CI. Then the CLI suite (`src/XrmTools.Cli/Tests`) with xUnit XML output. |
| VSIX inspection | Checks: required manifests (`extension.vsixmanifest`, `manifest.json`, `catalog.json`); all pkgdefs; extension, Core, Web API and Meta assemblies; code-generation, project and item templates (including `.vstman`); the wizard; manifest installation targets (`[17.14,)` for amd64/arm64) and assets. Also checks that no IDE-owned assemblies (EnvDTE, Interop, TemplateWizardInterface, Shell) are bundled, and the wizard's strong-name signature, token and 17.x contract references. |
| Payload inspection | For each of `cli/win-x64` and `cli/win-arm64`: required DLLs and runtime configs, framework-dependent layout with no apphost, bundled `dotnet/` runtime major version 11 and matching PE machine type. |
| Smoke tests | Extracts each payload and runs it with its bundled runtime. Runs `Test-Payload.ps1` (version, JSON help, schema discovery and an isolated environment profile lifecycle). Runs a private backend `hello` (protocol version 1) and an LSP `initialize`/shutdown for the SQL, FetchXML and OData servers. Every process has a timeout. On x64 hosts the arm64 payload cannot execute and is reported as *Not run* with a warning. |

Outputs go to `artifacts\verify` (now git-ignored): `summary.json`, `solution.binlog`, `test-results\*.trx` and the CLI xUnit XML. Nothing is installed, published or written machine-wide.

### Prerequisites

- Windows. Executing the arm64 payload also requires a Windows ARM64 host; x64 hosts verify it structurally only.
- Visual Studio 2026 (any edition, or Build Tools) 18.0+ with components:
  - `Microsoft.Component.MSBuild`
  - `Microsoft.NetCore.Component.SDK` (".NET SDK")
  - `Microsoft.VisualStudio.Workload.VisualStudioExtension` (or Build Tools `VisualStudioExtensionBuildTools`) for the VSSDK targets
  - `Microsoft.Net.Component.4.8.TargetingPack`
- .NET SDK 11.0.1xx (per `src/XrmTools.Cli/global.json`).
- `src\key.snk`, the private strong-name key from the maintainer (CI secret `STRONG_NAME_KEY_BASE64`).
- Network access on first build only. `IncludeCliInVsix.targets` downloads the SHA-512-verified .NET runtime zips for both RIDs and caches them in `src\XrmTools\obj\Release\VsixCliRuntimeCache`.

**On this machine:** the VS 2026 Build Tools installation lacks the .NET SDK component. To use it, add the component via the Visual Studio Installer:

```
"C:\Program Files (x86)\Microsoft Visual Studio\Installer\setup.exe" modify --installPath "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools" --add Microsoft.NetCore.Component.SDK
```

That change is machine-wide, so it was not applied here. The VS 2026 Enterprise and Insiders installations already qualify.

### Commands

```powershell
# Full verification: build, all tests, package, inspect, smoke
pwsh -File tools/Verify-XrmTools.ps1

# Use a specific MSBuild
pwsh -File tools/Verify-XrmTools.ps1 -MSBuildPath "C:\Program Files\Microsoft Visual Studio\18\Enterprise\MSBuild\Current\Bin\arm64\MSBuild.exe"

# Re-inspect and smoke-test an existing VSIX without rebuilding or testing
pwsh -File tools/Verify-XrmTools.ps1 -NoBuild -SkipTests

# Custom output folder
pwsh -File tools/Verify-XrmTools.ps1 -OutputDirectory artifacts\verify-custom
```

Exit code 0 means every stage passed. Any failure stops the run, prints the stage table and writes `summary.json`.

## Results

Machine: Windows 11 ARM64, VS 2026 Insiders 18.13 MSBuild 18.14.1 (`arm64`; selected by `vswhere -latest`), .NET SDK 11.0.101.

| Stage | Result | Seconds |
| --- | --- | ---: |
| Prerequisites | Passed | 0.7 |
| Restore and build solution (Release, VSIX) | Passed (0 errors), VSIX 89.5 MB | 54.6 (incremental) |
| XrmTools.Core.Tests | 330/330 passed | 8.8 |
| XrmTools.Meta.Xsd.Tests | 34/34 passed | 2.2 |
| XrmTools.Tests (VSIX) | 965/965 passed | 41.3 |
| XrmTools.WebApi.Tests | 4/4 passed | 6.5 |
| XrmTools.Cli.Tests | 1,223 total: 1,222 passed, 1 skipped (optional OASIS ABNF corpus) | 9.3 |
| VSIX inspection | Passed: 664 entries, 2 installation targets, wizard signed `26be58bdab7122ab`, references 17.0.0.0 | 2.0 |
| Payload inspection win-x64 / win-arm64 | Passed | < 0.1 |
| CLI smoke (`Test-Payload.ps1`) x64 / arm64 | Passed | 3.7 / 1.4 |
| Backend `hello` x64 / arm64 | Protocol version 1 | 0.5 / 0.2 |
| LSP `initialize` sql / fetchxml / odata (both RIDs) | 7 / 7 / 11 capabilities, clean exit, empty stderr | ≤ 0.6 each |

The x64 payload executed under ARM64 emulation.

Toolchain matrix for the wizard project alone, after the fix: VS 2022 17.14, VS 2026 Enterprise 18.14 and VS 2026 Build Tools 18.13 all compile it to identical 17.0.0.0 references. Before the fix, Build Tools failed, and VS 2026 produced 18.0.0.0 references.

Negative checks performed:

- Absent key: the wizard comes out delay-signed and the verifier fails.
- `-MSBuildPath` with Build Tools fails fast with the missing .NET SDK resolver component.
- `-MSBuildPath` with VS 2022 fails fast: MSBuild 17.14 cannot build .NET 10/11.

## Not done / remaining

- The VSIX was not installed or published, and not loaded in an experimental instance. Wizard loadability in VS 17.14 is verified by contract versions and signature, not by running the wizard.
- `src/Analyzers/XrmTools.Analyzers.Test` is built but not run, matching CI.
- CI workflows were not changed. `ci-vsix.yml` and `release-vsix.yml` already use a VS 2026-capable `windows-latest` MSBuild. A follow-up could run `tools/Verify-XrmTools.ps1 -NoBuild -SkipTests` after CI's signed packaging step, to gain the archive, wizard-contract and payload smoke checks.
- No live Dataverse integration testing (out of scope; the one skipped CLI test needs the optional external OASIS ABNF corpus).
- MessagePack 2.5.192 advisory warnings (NU1902/NU1903) are pre-existing and were left unchanged (no unrequested dependency upgrades).
- Build Tools 2026 on this machine needs the `Microsoft.NetCore.Component.SDK` component before it can build the solution (a machine-wide change, deliberately not made).

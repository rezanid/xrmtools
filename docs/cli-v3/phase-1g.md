# Phase 1G: authentication-aware metadata

## Design

Each profile has an opaque, shared authentication revision in the Xrm Tools
data directory (`XRMTOOLS_HOME` when set). The filename is a hash of the
case-insensitive profile name; the eight-byte mapped value is a counter, not
an account identifier, token, or credential. No credentials or revisions are
added to LSP notifications. The VSIX uses the CLI backend, and the backend,
standalone CLI commands, and all three standalone language servers use this
same mechanism.

An exclusive per-profile file lock serializes changes. A writer advances the
counter to an odd value before changing authentication or a profile, then to
an even value on exit, including failure or cancellation. Odd values are
unavailable for metadata. If a process dies during a change, another process
can recover the odd value only after acquiring the lock; recovery advances
the revision rather than reusing it. Mapped reads observe changes without a
filesystem watcher, disk opens, or authentication requests on each editor
request. Language servers check periodically (500 ms) to refresh diagnostics
and recover abandoned mutations, and check the revision on request paths too.
Opening the first mapping for a profile and mutating revisions do perform I/O.
An active mutation retains its mapping until it releases the writer lock.
Disposal cancels blocked initialization and writers waiting for a lock, and
closes mappings after retained operations finish; failed initialization
closes partially created mappings.

Explicit sign-in and sign-out are guarded around the authentication operation.
Profile additions, removals, renames, and changes advance revisions only for
the affected names; merely selecting another profile does not invalidate
either profile. A failed or canceled mutation may conservatively invalidate
the profile. Draft profile tests use separate authentication storage and do
not change the saved profile's revision.

Backend token leases are bound to a revision. The saved profile is checked
once per revision, a cached lease is discarded when that revision changes,
and token acquisition and HTTP sends are guarded against intervening changes.
An observed principal change on renewal advances the revision; renewal for the
same known principal does not. A revision-enabled connection rejects a lease
whose principal is unknown. A concurrent change during renewal fails the
request instead of associating an older token with a newer revision.

The SQL, FetchXML, and OData servers include the revision in environment cache
keys. They supersede old metadata work and recheck the selected environment,
revision, and applicable document state before returning asynchronous editor
results. Old work can finish, but its cache key cannot satisfy a new
revision. Entries for unchanged profiles can remain warm, subject to normal
cache eviction. This does not introduce persistent or shared metadata
caching, and does not change the public CLI syntax or Runtime API.

## Boundaries and limitations

- Participation requires processes to use the same local Xrm Tools data
  directory and this version of the code. External edits to profile files,
  authentication storage, OS account state, environment variables, or
  revision files do not advance the revision. An external account change may
  be detected at a later token renewal if a process has a previous principal,
  but immediate invalidation is not guaranteed. Server-side permission changes
  under an unchanged principal are also outside this mechanism.
- Already-sent HTTP requests cannot be recalled or rolled back. A changed
  revision rejects their response when observed, and language-server results
  are checked again after asynchronous metadata work. Those checks do not
  provide an atomic transaction with cross-process changes and transport
  delivery: a change occurring after a final check can race with a response
  or diagnostic already being serialized or delivered. This is an accepted
  consistency boundary. The periodic refresh subsequently clears or
  recomputes diagnostics; its 500 ms interval is not a hard real-time deadline.
- The revision directory must not be deleted or replaced while processes are
  using it. On Unix, .NET's file sharing uses advisory, best-effort locking:
  isolation is not guaranteed if file locking is disabled (for example with
  `DOTNET_SYSTEM_IO_DISABLEFILELOCKING`) or unsupported by the filesystem,
  or if non-participating programs ignore the lock. Locking, mapping,
  recovery, and both VSIX payloads were exercised on Windows; Linux, macOS,
  and network-filesystem behavior have not been validated. OS paging can still
  cause occasional mapping page faults.
- No authenticated live Dataverse or real VSIX editor session was available
  for this validation. Synthetic tests do not establish end-to-end behavior
  for external identity providers, broker state, or network failures.

## Validation and measurements

On Windows 11 ARM64 with .NET SDK 11.0.101 and runtime 11.0.1, the Release CLI
suite completed with **1,127 passed, one skipped** (the optional published
OData ABNF corpus was not configured). The suite includes separate-store and
child-process sign-out invalidation and crash recovery, cancellation,
profile-scoped invalidation, cached-token invalidation, same-principal
renewal, changed principals, HTTP races, environment switching, and stale
in-flight language-server completions. Concurrent process initialization and
writers, mutation disposal, cancellation of blocked initialization and
waiting writers, failed mapping initialization, and late old-revision cache
completion are also covered. A late HTTP send after
identity change is rejected. Tests use controlled authentication and
metadata, not real Entra or Dataverse.

Both `win-x64` and `win-arm64` VSIX CLI staging targets and their
`Test-Payload.ps1` smoke checks passed. A full VSIX container build was
attempted but did not complete: after configuring the installed SDK path and
disabling the unavailable workload resolver, the existing template project
failed with duplicate `EnvDTE`/`Microsoft.VisualStudio.Interop` type
references. Building that template project directly reproduces the failure;
its project and source files match the pre-Phase-1G `HEAD` and do not depend
on the modified CLI projects. This establishes that the failure is independent
of these changes in the current build environment, not that every earlier
environment fails. The packaging check therefore verifies staged payloads,
not an installed or complete VSIX. Restore reported existing MessagePack
advisories.

Warm LSP measurements below use in-memory client and server transports,
synthetic 100-item metadata, 1,000 measured completions per run, and total
process allocation (client plus server). Each run observed one metadata load
including warmup; no additional metadata requests occurred during measurement.
For SQL and FetchXML, each mode had 1,500 warmup completions after an initial
discarded process warmup and was run in the order off/on/on/off. Numbers are
ranges across the two measured runs:

| Server | Revision checks | p50 ms | p95 ms | Bytes/op |
|---|---|---:|---:|---:|
| SQL | off | 0.208-0.247 | 0.346-0.382 | 87,631-88,614 |
| SQL | on | 0.205-0.225 | 0.341-0.365 | 87,628-87,887 |
| FetchXML | off | 0.218-0.220 | 0.375-0.377 | 106,484-106,487 |
| FetchXML | on | 0.211-0.218 | 0.385-0.391 | 106,486-106,487 |
| OData | off | 0.566-0.628 | 0.811-0.883 | 162,989-163,036 |
| OData | on | 0.577-0.620 | 0.822-0.999 | 163,001-163,082 |

OData modes ran in separate processes after 250 warmup completions, once in
each order. These
measurements show no extra warm metadata loads and small observed allocation
differences, but are not a production latency guarantee. SQL timings in
particular varied substantially during JIT warmup and with execution order;
the ranges should not be interpreted as a precise overhead estimate.

To repeat the tests and measurements from the repository root in PowerShell:

```powershell
dotnet build src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore
$env:XRMTOOLS_MEASURE_LSP = '1'
dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore -- -method XrmTools.Cli.Tests.LanguageServerIdentityPerformanceTests.MeasureWarmCompletion
foreach ($mode in @('0', '1')) {
    $env:XRMTOOLS_MEASURE_LSP_REVISIONS = $mode
    dotnet run --project src\XrmTools.Cli\Tests\XrmTools.Cli.Tests.csproj -c Release --no-build --no-restore -- -method XrmTools.Cli.Tests.ODataLanguageServerTests.MeasureLspSerialization
}
```

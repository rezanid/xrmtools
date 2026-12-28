#Requires -Version 7.5
<#
.SYNOPSIS
    Provisions an Equipment Rental dataset into a verified Dataverse environment with PSDataverse, and verifies it.

.DESCRIPTION
    1. Generates the dataset offline and checks it against the committed manifest.
    2. Loads the explicitly selected PSDataverse build and checks the capabilities the settings need.
    3. Verifies the target (organization ID and URL), the XrmTools publisher, the EquipmentRental solution and the
       xrmt_FixtureStamp definition.
    4. Guard (read-only): scans the sample tables, classifies every candidate row as Fixture, Conflict or Foreign,
       and plans the writes. A conflict stops the run. If rows would be removed, rows outside the fixture that
       reference them stop the run as well. -WhatIf stops here and prints the plan and stages (dry run).
    5. Marks the stamp incomplete, then writes stage by stage in dependency order, streaming rows from the dataset
       files through the configured PSDataverse transport. The first stage with a failed item stops the run.
    6. Re-scans, verifies the fixture against the manifest (rows, aggregates including calculated columns, createdon)
       and only then marks the stamp complete.

    A converged environment with a current stamp produces no writes at all. Recovery from any failure or
    interruption is to run the script again: every write is an ID-addressed upsert, a diffed association or a
    fixture-owned delete. The stamp stays incomplete until a run verifies.

.EXAMPLE
    # Dry run: what would be written, without writing.
    pwsh ./samples/EquipmentRental/scripts/Publish-EquipmentRentalData.ps1 -Dataset minimal -PSDataverseModulePath C:\builds\PSDataverse -WhatIf

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/Publish-EquipmentRentalData.ps1 -Dataset minimal -PSDataverseModulePath C:\builds\PSDataverse -Confirm:$false
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [ValidateSet('minimal', 'demo', 'standard', 'large')][string] $Dataset = 'minimal',
    # PSDataverse.psd1, or the folder containing it. Exactly one of this and -UseInstalledPSDataverse is required.
    [string] $PSDataverseModulePath,
    [switch] $UseInstalledPSDataverse,
    # JSON with per-table, per-operation Transport, ChunkSize and MaxDop. See README.
    [string] $SettingsPath,
    # Write a JSON run report (plan, stages, timings, verification) here.
    [string] $ReportPath,
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
# -WhatIf means dry run: everything read-only still runs (generation, scan, report); only the write gate below stops.
$dryRun = [bool]$WhatIfPreference
$WhatIfPreference = $false
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Data.psm1')
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1')
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Provisioning.psm1')

$sample = Split-Path -Parent $PSScriptRoot
$runId = [guid]::NewGuid().ToString()
$startedOn = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
$total = [Diagnostics.Stopwatch]::StartNew()
$timings = [ordered]@{}
function Measure-Step([string] $Name, [scriptblock] $Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { & $Action } finally { $timings[$Name] = $watch.ElapsedMilliseconds }
}

# 1. Dataset (offline)
$directory = Join-Path $sample "artifacts\data\$Dataset"
$committedManifest = Join-Path $sample "data\manifests\$Dataset.json"
$generated = Measure-Step 'generate' { New-EquipmentRentalDataset -Dataset $Dataset -OutputDirectory $directory }
$expectedJson = Get-Content -Raw -LiteralPath $committedManifest | ConvertFrom-Json | ConvertTo-Json -Depth 10 -Compress
$actualJson = Get-Content -Raw -LiteralPath (Join-Path $directory 'manifest.json') | ConvertFrom-Json | ConvertTo-Json -Depth 10 -Compress
if ($expectedJson -ne $actualJson) { throw "Generated $Dataset data differs from data/manifests/$Dataset.json; refusing to provision unreviewed data." }
$manifest = Get-Content -Raw -LiteralPath $committedManifest | ConvertFrom-EquipmentRentalJson

# 2-3. PSDataverse, target, solution
$parameters = @{ PSDataverseModulePath = $PSDataverseModulePath; UseInstalledPSDataverse = $UseInstalledPSDataverse; SettingsPath = $SettingsPath; EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$session = Measure-Step 'connect' { Initialize-EquipmentRentalProvisioning @parameters }
$target = $session.Target
Write-Host "PSDataverse $($session.PSDataverse.Version) ($($session.PSDataverse.Source): $($session.PSDataverse.Path))"
Write-Host "Target: $($target.FriendlyName) ($($target.Url)), organization $($target.OrganizationId); EquipmentRental $($session.SolutionVersion)"
$expectedStamp = New-EquipmentRentalFixtureStamp -Dataset $Dataset -Status complete -GeneratorVersion ([int]$manifest['generatorVersion']) `
    -ManifestSha256 (Get-EquipmentRentalManifestHash $committedManifest) -SolutionVersion $session.SolutionVersion -RunId $runId -Operation publish -StartedOn $startedOn
$stampCurrent = Test-EquipmentRentalFixtureStampCurrent $session.Stamp.Value $expectedStamp
$stampText = if ($session.Stamp.Value) { "$($session.Stamp.Value['dataset']) $($session.Stamp.Value['status'])$(if (-not $stampCurrent) { ' (not current)' })" } else { 'none' }
Write-Host "Stamp: $stampText"

# 4. Guard (read-only)
$index = Get-EquipmentRentalDatasetIndex -Model $session.Model -DatasetDirectory $directory
$live = Measure-Step 'scan' { Get-EquipmentRentalLiveState -Target $target -Model $session.Model -Index $index -IdsPerQuery $session.Settings.Defaults['Read'].ChunkSize }
$plan = New-EquipmentRentalProvisioningPlan -Model $session.Model -DatasetDirectory $directory -Live $live -Index $index
Write-Host ("Scan: {0} request(s) in {1:N0} ms" -f $live.Requests, $live.Ms)
Format-EquipmentRentalPlan $plan | Format-Table -AutoSize | Out-String -Width 160 | Write-Host
if ($plan.Conflicts.Count) {
    $plan.Conflicts | Select-Object -First 20 | Format-Table Table, Id, Key -AutoSize | Out-String | Write-Host
    throw "$($plan.Conflicts.Count) row(s) use fixture keys or IDs but are not fixture rows. Nothing was written."
}
$foreign = $null
if (@($plan.Tables.Values | Where-Object { $_.Removals.Count }).Count) {
    $foreign = Measure-Step 'foreignReferences' { Find-EquipmentRentalForeignReference -Target $target -Model $session.Model -Plan $plan -Live $live -Settings $session.Settings }
    Write-Host ("Foreign references: {0} relationship(s), {1} quer(ies) in {2:N0} ms; {3} reference(s), {4} failure(s)" -f $foreign.Relationships, $foreign.Queries, $foreign.Ms, $foreign.References.Count, $foreign.Failures.Count)
    if ($foreign.Allowed.Count) { Write-Host ("  allowed system-maintained dependents: {0}" -f (($foreign.Allowed.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join ', ')) }
    if ($foreign.References.Count -or $foreign.Failures.Count) {
        $foreign.References | Select-Object -First 20 | Format-Table -AutoSize | Out-String | Write-Host
        $foreign.Failures | Select-Object -First 20 | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
        throw 'Rows outside the fixture reference rows this run would delete, or references could not be checked. Nothing was written.'
    }
}

$stages = Get-EquipmentRentalStage $plan
$report = [ordered]@{
    runId = $runId; operation = 'publish'; dataset = $Dataset; startedOn = $startedOn
    target = [ordered]@{ url = $target.Url; organizationId = "$($target.OrganizationId)"; solutionVersion = $session.SolutionVersion }
    psDataverse = [ordered]@{ version = $session.PSDataverse.Version; path = $session.PSDataverse.Path; source = $session.PSDataverse.Source }
    plannedWrites = $plan.Writes; plan = @(Format-EquipmentRentalPlan $plan); scanRequests = $live.Requests
    foreignReferenceQueries = if ($foreign) { $foreign.Queries } else { 0 }; foreignReferencesAllowed = if ($foreign) { $foreign.Allowed } else { $null }
    stages = @(); verification = @(); result = $null; timingsMs = $timings
}
function Write-Report([string] $Result) {
    $report.result = $Result
    $report.totalMs = $total.ElapsedMilliseconds
    if ($ReportPath) { $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
}

if ($plan.Writes -eq 0 -and $stampCurrent) {
    $problems = @(Test-EquipmentRentalFixture -Plan $plan -Live $live -Manifest $manifest)
    $report.verification = $problems
    if ($problems) { $problems | ForEach-Object { Write-Host "  x $_" }; Write-Report 'verify-failed'; throw "The $Dataset fixture has a current stamp but does not verify; run again after investigating." }
    Write-Host "The $Dataset fixture is current and verified; nothing to write."
    Write-Report 'unchanged'
    return
}

if ($dryRun) {
    $stages | ForEach-Object {
        $setting = Get-EquipmentRentalStageSetting -Settings $session.Settings -Table $_.Table -Operation $_.Operation
        [pscustomobject]@{ Stage = $_.Name; Items = $_.Count; Transport = $setting.Transport; ChunkSize = $setting.ChunkSize; MaxDop = $setting.MaxDop }
    } | Format-Table -AutoSize | Out-String | Write-Host
    Write-Report 'dry-run'
    return
}
if (-not $PSCmdlet.ShouldProcess("$($target.Url)", "Provision $Dataset ($($plan.Writes) write(s) in $(@($stages).Count) stage(s))")) { Write-Report 'declined'; return }

# 5. Apply
$incomplete = New-EquipmentRentalFixtureStamp -Dataset $Dataset -Status incomplete -GeneratorVersion $expectedStamp.generatorVersion `
    -ManifestSha256 $expectedStamp.manifestSha256 -SolutionVersion $session.SolutionVersion -RunId $runId -Operation publish -StartedOn $startedOn
Set-EquipmentRentalFixtureStamp -Target $target -Current $session.Stamp -Stamp $incomplete -Confirm:$false
$stamp = Get-EquipmentRentalFixtureStamp $target
Write-Host "Stamp: $Dataset incomplete (run $runId)"
$results = @(Measure-Step 'apply' { Invoke-EquipmentRentalStagePlan -Session $session -Plan $plan -DatasetDirectory $directory })
$report.stages = $results
$failedStage = $results | Where-Object Failed | Select-Object -First 1

# 6. Verify, then stamp
$live = Measure-Step 'verifyScan' { Get-EquipmentRentalLiveState -Target $target -Model $session.Model -Index $index -IdsPerQuery $session.Settings.Defaults['Read'].ChunkSize }
$after = New-EquipmentRentalProvisioningPlan -Model $session.Model -DatasetDirectory $directory -Live $live -Index $index
$problems = @(Test-EquipmentRentalFixture -Plan $after -Live $live -Manifest $manifest)
$report.verification = $problems
if ($failedStage -or $problems) {
    if ($failedStage) { Write-Host "Stage '$($failedStage.Stage)' failed: $($failedStage.Rejected) rejected, $($failedStage.Ambiguous) ambiguous. Ambiguous writes were reconciled by re-reading the target:" }
    $problems | ForEach-Object { Write-Host "  x $_" }
    Write-Report 'failed'
    throw "Provisioning $Dataset did not verify ($($after.Writes) write(s) still pending). The stamp stays incomplete; run the script again to converge."
}
$complete = $expectedStamp
$complete.completedOn = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
Set-EquipmentRentalFixtureStamp -Target $target -Current $stamp -Stamp $complete -Confirm:$false
$written = ($results | Measure-Object -Property Succeeded -Sum).Sum
Write-Host ("Provisioned and verified {0}: {1} write(s) in {2:N1} s; stamp complete." -f $Dataset, $written, $total.Elapsed.TotalSeconds)
Write-Report 'provisioned'

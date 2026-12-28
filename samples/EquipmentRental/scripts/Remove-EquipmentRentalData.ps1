#Requires -Version 7.5
<#
.SYNOPSIS
    Removes every Equipment Rental fixture row and pair from a verified Dataverse environment, and nothing else.

.DESCRIPTION
    Cleanup is a transition to the empty dataset:
    1. Guard (read-only): scans the sample tables; only rows whose ID is the deterministic ID of their natural key
       (Fixture) are candidates. Conflicts stop the run. Rows outside the fixture that reference a fixture row
       (through any 1:N or N:N relationship, including system tables) stop the run before anything is deleted.
       -WhatIf stops here and prints the removal stages (dry run).
    2. Marks the stamp "removing", so read-only tests fail closed from the first delete.
    3. Disassociates fixture equipment-tag pairs, then deletes fixture rows children first (self-referencing tables
       leaves first), one ID at a time unless settings say otherwise. A row that is already gone counts as removed.
    4. Re-scans; only when no fixture rows or pairs remain is the stamp value removed.

    Foreign rows, other solutions and table definitions are never touched. Clear-DataverseTable and BulkDelete are
    not used.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/Remove-EquipmentRentalData.ps1 -PSDataverseModulePath C:\builds\PSDataverse -WhatIf
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $PSDataverseModulePath,
    [switch] $UseInstalledPSDataverse,
    [string] $SettingsPath,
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
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1')
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Provisioning.psm1')

$runId = [guid]::NewGuid().ToString()
$startedOn = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
$total = [Diagnostics.Stopwatch]::StartNew()

$parameters = @{ PSDataverseModulePath = $PSDataverseModulePath; UseInstalledPSDataverse = $UseInstalledPSDataverse; SettingsPath = $SettingsPath; EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$session = Initialize-EquipmentRentalProvisioning @parameters
$target = $session.Target
Write-Host "PSDataverse $($session.PSDataverse.Version) ($($session.PSDataverse.Source): $($session.PSDataverse.Path))"
Write-Host "Target: $($target.FriendlyName) ($($target.Url)), organization $($target.OrganizationId)"
$current = $session.Stamp.Value
Write-Host "Stamp: $(if ($current) { "$($current['dataset']) $($current['status'])" } else { 'none' })"

# 1. Guard (read-only). The empty index has no target IDs, so every fixture row is a removal.
$index = Get-EquipmentRentalDatasetIndex -Model $session.Model -DatasetDirectory $null
$timings = [ordered]@{}
function Measure-Step([string] $Name, [scriptblock] $Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { & $Action } finally { $timings[$Name] = $watch.ElapsedMilliseconds }
}
$live = Measure-Step 'scan' { Get-EquipmentRentalLiveState -Target $target -Model $session.Model -Index $index -IdsPerQuery $session.Settings.Defaults['Read'].ChunkSize }
$plan = New-EquipmentRentalProvisioningPlan -Model $session.Model -DatasetDirectory $null -Live $live -Index $index
Write-Host ("Scan: {0} request(s) in {1:N0} ms" -f $live.Requests, $live.Ms)
Format-EquipmentRentalPlan $plan | Select-Object Table, Present, Foreign, Remove | Format-Table -AutoSize | Out-String | Write-Host
if ($plan.Conflicts.Count) {
    $plan.Conflicts | Select-Object -First 20 | Format-Table Table, Id, Key -AutoSize | Out-String | Write-Host
    throw "$($plan.Conflicts.Count) row(s) use fixture keys or IDs but are not fixture rows. Nothing was deleted."
}
$foreign = $null
if ($plan.Writes) {
    $foreign = Measure-Step 'foreignReferences' { Find-EquipmentRentalForeignReference -Target $target -Model $session.Model -Plan $plan -Live $live -Settings $session.Settings }
    Write-Host ("Foreign references: {0} relationship(s), {1} quer(ies) in {2:N0} ms; {3} reference(s), {4} failure(s)" -f $foreign.Relationships, $foreign.Queries, $foreign.Ms, $foreign.References.Count, $foreign.Failures.Count)
    if ($foreign.Allowed.Count) { Write-Host ("  allowed system-maintained dependents: {0}" -f (($foreign.Allowed.GetEnumerator() | ForEach-Object { "$($_.Key) $($_.Value)" }) -join ', ')) }
    if ($foreign.References.Count -or $foreign.Failures.Count) {
        $foreign.References | Select-Object -First 20 | Format-Table -AutoSize | Out-String | Write-Host
        $foreign.Failures | Select-Object -First 20 | Format-Table -AutoSize | Out-String -Width 200 | Write-Host
        throw 'Rows outside the fixture reference fixture rows, or references could not be checked. Nothing was deleted.'
    }
}

$report = [ordered]@{
    runId = $runId; operation = 'remove'; startedOn = $startedOn
    target = [ordered]@{ url = $target.Url; organizationId = "$($target.OrganizationId)" }
    psDataverse = [ordered]@{ version = $session.PSDataverse.Version; path = $session.PSDataverse.Path; source = $session.PSDataverse.Source }
    plannedWrites = $plan.Writes; foreignReferenceQueries = if ($foreign) { $foreign.Queries } else { 0 }; foreignReferencesAllowed = if ($foreign) { $foreign.Allowed } else { $null }; stages = @(); verification = @(); result = $null; timingsMs = $timings
}
function Write-Report([string] $Result) {
    $report.result = $Result
    $report.totalMs = $total.ElapsedMilliseconds
    if ($ReportPath) { $report | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $ReportPath -Encoding utf8 }
}

if ($plan.Writes -eq 0 -and -not $session.Stamp.ValueId) { Write-Host 'No fixture rows, pairs or stamp; nothing to remove.'; Write-Report 'unchanged'; return }
$stages = Get-EquipmentRentalStage $plan
if ($dryRun) {
    $stages | ForEach-Object {
        $setting = Get-EquipmentRentalStageSetting -Settings $session.Settings -Table $_.Table -Operation $_.Operation
        [pscustomobject]@{ Stage = $_.Name; Items = $_.Count; Transport = $setting.Transport; ChunkSize = $setting.ChunkSize; MaxDop = $setting.MaxDop }
    } | Format-Table -AutoSize | Out-String | Write-Host
    Write-Report 'dry-run'
    return
}
if (-not $PSCmdlet.ShouldProcess("$($target.Url)", "Remove the fixture ($($plan.Writes) write(s) in $(@($stages).Count) stage(s))")) { Write-Report 'declined'; return }

# 2-3. Stamp first, then removals
$dataset = if ($current -and $current['dataset']) { [string]$current['dataset'] } else { 'unknown' }
$removing = New-EquipmentRentalFixtureStamp -Dataset $dataset -Status removing -GeneratorVersion $(if ($current) { [int]$current['generatorVersion'] } else { 0 }) `
    -ManifestSha256 $(if ($current -and $current['manifestSha256']) { [string]$current['manifestSha256'] } else { 'n/a' }) -SolutionVersion $session.SolutionVersion `
    -RunId $runId -Operation remove -StartedOn $startedOn
Set-EquipmentRentalFixtureStamp -Target $target -Current $session.Stamp -Stamp $removing -Confirm:$false
$results = @(Measure-Step 'apply' { Invoke-EquipmentRentalStagePlan -Session $session -Plan $plan -DatasetDirectory $null })
$report.stages = $results

# 4. Verify, then remove the stamp
$live = Measure-Step 'verifyScan' { Get-EquipmentRentalLiveState -Target $target -Model $session.Model -Index $index -IdsPerQuery $session.Settings.Defaults['Read'].ChunkSize }
$after = New-EquipmentRentalProvisioningPlan -Model $session.Model -DatasetDirectory $null -Live $live -Index $index
$problems = @(Test-EquipmentRentalFixture -Plan $after -Live $live)
$report.verification = $problems
if ($problems) {
    $problems | ForEach-Object { Write-Host "  x $_" }
    Write-Report 'failed'
    throw 'Cleanup did not complete. The stamp stays "removing"; run the script again to converge.'
}
Remove-EquipmentRentalFixtureStamp -Target $target -Current (Get-EquipmentRentalFixtureStamp $target) -Confirm:$false
$removed = ($results | Measure-Object -Property Succeeded -Sum).Sum
Write-Host ("Removed the fixture: {0} write(s) in {1:N1} s; no fixture rows, pairs or stamp remain." -f $removed, $total.Elapsed.TotalSeconds)
Write-Report 'removed'

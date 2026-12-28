#Requires -Version 7.5
<#
.SYNOPSIS
    Verifies, read-only, that an Equipment Rental dataset is provisioned exactly and that its stamp is current.

.DESCRIPTION
    Generates the dataset offline, verifies the target, scans the sample tables and checks:
      - no conflicts (rows at fixture keys or IDs that are not fixture rows);
      - no pending writes: every fixture row, lookup, state and N:N pair matches the dataset, and no extra
        fixture rows exist;
      - createdon equals the generated overriddencreatedon;
      - row counts and aggregates (including the calculated xrmt_days and xrmt_linetotal) equal the committed
        manifest;
      - the xrmt_FixtureStamp value names this dataset, generator, manifest and solution version, with status
        complete.
    Sends GET requests only. Exits with 1 when anything differs.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/Test-EquipmentRentalData.ps1 -Dataset minimal -UseInstalledPSDataverse
#>
[CmdletBinding()]
param(
    [ValidateSet('minimal', 'demo', 'standard', 'large')][string] $Dataset = 'minimal',
    [string] $PSDataverseModulePath,
    [switch] $UseInstalledPSDataverse,
    [string] $SettingsPath,
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Data.psm1')
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1')
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Provisioning.psm1')

$sample = Split-Path -Parent $PSScriptRoot
$watch = [Diagnostics.Stopwatch]::StartNew()
$directory = Join-Path $sample "artifacts\data\$Dataset"
$committedManifest = Join-Path $sample "data\manifests\$Dataset.json"
[void](New-EquipmentRentalDataset -Dataset $Dataset -OutputDirectory $directory)
$manifest = Get-Content -Raw -LiteralPath $committedManifest | ConvertFrom-EquipmentRentalJson

$parameters = @{ PSDataverseModulePath = $PSDataverseModulePath; UseInstalledPSDataverse = $UseInstalledPSDataverse; SettingsPath = $SettingsPath; EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$session = Initialize-EquipmentRentalProvisioning @parameters
$index = Get-EquipmentRentalDatasetIndex -Model $session.Model -DatasetDirectory $directory
$live = Get-EquipmentRentalLiveState -Target $session.Target -Model $session.Model -Index $index -IdsPerQuery $session.Settings.Defaults['Read'].ChunkSize
$plan = New-EquipmentRentalProvisioningPlan -Model $session.Model -DatasetDirectory $directory -Live $live -Index $index

$problems = [Collections.Generic.List[string]]::new()
foreach ($problem in Test-EquipmentRentalFixture -Plan $plan -Live $live -Manifest $manifest) { $problems.Add($problem) }
$expected = New-EquipmentRentalFixtureStamp -Dataset $Dataset -Status complete -GeneratorVersion ([int]$manifest['generatorVersion']) `
    -ManifestSha256 (Get-EquipmentRentalManifestHash $committedManifest) -SolutionVersion $session.SolutionVersion -RunId 'n/a' -Operation verify -StartedOn 'n/a'
$stamp = $session.Stamp.Value
if (-not (Test-EquipmentRentalFixtureStampCurrent $stamp $expected)) {
    $problems.Add($(if ($stamp) { "stamp: $($stamp['dataset']) $($stamp['status']) (generator $($stamp['generatorVersion']), solution $($stamp['solutionVersion'])) is not a complete $Dataset stamp for this manifest and solution $($session.SolutionVersion)" } else { 'stamp: no xrmt_FixtureStamp value' }))
}

$rows = ($live.Tables.Values | ForEach-Object { $_.Rows.Count } | Measure-Object -Sum).Sum
Write-Host ("{0} at {1}: {2} fixture row(s), {3} pair(s), {4} foreign row(s) ignored; {5} request(s), {6:N0} ms (PSDataverse {7})" -f `
        $Dataset, $session.Target.Url, $rows, $live.Pairs.Count, (($live.Tables.Values | ForEach-Object Foreign | Measure-Object -Sum).Sum), $live.Requests, $watch.ElapsedMilliseconds, $session.PSDataverse.Version)
if ($problems.Count) {
    $problems | ForEach-Object { Write-Host "  x $_" }
    Write-Error "The $Dataset fixture does not verify ($($problems.Count) problem(s))." -ErrorAction Continue
    exit 1
}
Write-Host "  verified: rows, lookups, states, pairs, createdon, manifest aggregates and stamp"

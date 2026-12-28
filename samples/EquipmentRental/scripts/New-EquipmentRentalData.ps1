#Requires -Version 7.5
<#
.SYNOPSIS
    Generates Equipment Rental datasets offline and checks them against the committed manifests.

.DESCRIPTION
    Writes one NDJSON file per table and a manifest.json for each requested dataset. No Dataverse connection
    or credentials are used. Generation is deterministic: the same inputs produce byte-identical files on every
    machine.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset demo

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset all -Check

.EXAMPLE
    # After an intentional change to core data, word lists or generation rules:
    pwsh ./samples/EquipmentRental/scripts/New-EquipmentRentalData.ps1 -Dataset all -UpdateManifest
#>
[CmdletBinding()]
param(
    # minimal, demo, standard, large or all. Comma-separated values are accepted, including through pwsh -File.
    [string[]] $Dataset = 'minimal',

    # Defaults to samples/EquipmentRental/artifacts/data (git-ignored).
    [string] $OutputDirectory,

    # Fail when a generated manifest differs from data/manifests/<dataset>.json.
    [switch] $Check,

    # Replace data/manifests/<dataset>.json with the generated manifest.
    [switch] $UpdateManifest,

    # Write generation metrics (time, memory, allocations) as JSON; used by tests/Measure-EquipmentRentalData.ps1.
    [string] $MetricsPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

if ($Check -and $UpdateManifest) { throw 'Use either -Check or -UpdateManifest, not both.' }
$sample = Split-Path -Parent $PSScriptRoot
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Data.psm1') -Force
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $sample 'artifacts\data' }
$Dataset = @($Dataset -split ',' | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
foreach ($name in $Dataset) {
    if ($name -notin 'minimal', 'demo', 'standard', 'large', 'all') { throw "Unknown dataset '$name'. Use minimal, demo, standard, large or all." }
}
if ($Dataset -contains 'all') { $Dataset = 'minimal', 'demo', 'standard', 'large' }

$process = [Diagnostics.Process]::GetCurrentProcess()
$process.Refresh()
$baselineWorkingSet = $process.WorkingSet64
$results = foreach ($name in $Dataset) {
    $directory = Join-Path $OutputDirectory $name
    $allocated = [GC]::GetTotalAllocatedBytes($false)
    $collections = [GC]::CollectionCount(2)
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $manifest = New-EquipmentRentalDataset -Dataset $name -OutputDirectory $directory
    $watch.Stop()
    $process.Refresh()

    $committedPath = Join-Path $sample "data\manifests\$name.json"
    $generatedPath = Join-Path $directory 'manifest.json'
    $status = 'Generated'
    if ($UpdateManifest) {
        Copy-Item -LiteralPath $generatedPath -Destination $committedPath -Force
        $status = 'Manifest updated'
    }
    elseif ($Check) {
        $expected = if (Test-Path -LiteralPath $committedPath) { (Get-Content -Raw -LiteralPath $committedPath | ConvertFrom-Json | ConvertTo-Json -Depth 10 -Compress) }
        $actual = Get-Content -Raw -LiteralPath $generatedPath | ConvertFrom-Json | ConvertTo-Json -Depth 10 -Compress
        $status = if ($expected -eq $actual) { 'Matches manifest' } else { 'MANIFEST MISMATCH' }
    }

    [pscustomobject]@{
        Dataset          = $name
        Rows             = $manifest.rows
        Seconds          = [math]::Round($watch.Elapsed.TotalSeconds, 2)
        RowsPerSecond    = [math]::Round($manifest.rows / [math]::Max($watch.Elapsed.TotalSeconds, 0.001))
        MegabytesWritten = [math]::Round(($manifest.tables.Values | ForEach-Object { $_.bytes } | Measure-Object -Sum).Sum / 1MB, 1)
        PeakWorkingSetMB = [math]::Round($process.PeakWorkingSet64 / 1MB)
        BaselineWorkingSetMB = [math]::Round($baselineWorkingSet / 1MB)
        AllocatedMB      = [math]::Round(([GC]::GetTotalAllocatedBytes($false) - $allocated) / 1MB)
        Gen2Collections  = [GC]::CollectionCount(2) - $collections
        Status           = $status
        Output           = $directory
    }
}

if ($MetricsPath) { $results | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $MetricsPath -Encoding utf8 }
$results | Format-Table Dataset, Rows, Seconds, RowsPerSecond, MegabytesWritten, PeakWorkingSetMB, Status -AutoSize | Out-Host
if ($results | Where-Object Status -EQ 'MANIFEST MISMATCH') {
    Write-Error 'Generated data differs from the committed manifest. Review the change, then run with -UpdateManifest if it is intentional.'
    exit 1
}

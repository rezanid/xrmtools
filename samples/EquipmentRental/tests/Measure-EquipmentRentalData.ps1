#Requires -Version 7.5
<#
.SYNOPSIS
    Measures generation time, throughput, memory and allocations for each Equipment Rental dataset.

.DESCRIPTION
    Every iteration runs in a fresh `pwsh -NoProfile` process, so peak working set and allocations belong to one
    dataset and include module loading and JIT warm-up, as a developer or CI job would experience them. Each run
    also checks the generated files against the committed manifest, so a measurement never reports numbers for
    incorrect output. The median of the iterations is reported; minimum and maximum time show the spread.

.EXAMPLE
    pwsh ./samples/EquipmentRental/tests/Measure-EquipmentRentalData.ps1

.EXAMPLE
    pwsh ./samples/EquipmentRental/tests/Measure-EquipmentRentalData.ps1 -Dataset large -Iterations 1
#>
[CmdletBinding()]
param(
    [ValidateSet('minimal', 'demo', 'standard', 'large')]
    [string[]] $Dataset = ('minimal', 'demo', 'standard', 'large'),

    [ValidateRange(1, 20)]
    [int] $Iterations = 3,

    # Large is measured once unless -Iterations is given explicitly; it takes most of a minute per run.
    [switch] $RepeatLarge
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$script = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\New-EquipmentRentalData.ps1'
$work = Join-Path ([IO.Path]::GetTempPath()) ('er-measure-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null

function Get-Median([double[]] $values) {
    $sorted = [double[]]($values | Sort-Object)
    $middle = [int][math]::Floor($sorted.Length / 2)
    if ($sorted.Length % 2) { return $sorted[$middle] }
    return ($sorted[$middle - 1] + $sorted[$middle]) / 2
}

try {
    $summary = foreach ($name in $Dataset) {
        $count = if ($name -eq 'large' -and -not $RepeatLarge -and -not $PSBoundParameters.ContainsKey('Iterations')) { 1 } else { $Iterations }
        $runs = for ($i = 1; $i -le $count; $i++) {
            $metrics = Join-Path $work "$name-$i.json"
            $output = Join-Path $work "data-$i"
            & pwsh -NoProfile -File $script -Dataset $name -OutputDirectory $output -Check -MetricsPath $metrics | Out-Null
            if ($LASTEXITCODE -ne 0) { throw "Generation of '$name' failed or differed from its manifest (exit code $LASTEXITCODE)." }
            Get-Content -Raw -LiteralPath $metrics | ConvertFrom-Json
            Remove-Item -LiteralPath $output -Recurse -Force
        }
        $seconds = [double[]]($runs | ForEach-Object Seconds)
        $median = Get-Median $seconds
        [pscustomobject]@{
            Dataset          = $name
            Runs             = $count
            Rows             = $runs[0].Rows
            MedianSeconds    = [math]::Round($median, 2)
            MinSeconds       = [math]::Round(($seconds | Measure-Object -Minimum).Minimum, 2)
            MaxSeconds       = [math]::Round(($seconds | Measure-Object -Maximum).Maximum, 2)
            RowsPerSecond    = [math]::Round($runs[0].Rows / $median)
            MegabytesWritten = $runs[0].MegabytesWritten
            PeakWorkingSetMB = Get-Median ([double[]]($runs | ForEach-Object PeakWorkingSetMB))
            OverBaselineMB   = Get-Median ([double[]]($runs | ForEach-Object { $_.PeakWorkingSetMB - $_.BaselineWorkingSetMB }))
            AllocatedMB      = Get-Median ([double[]]($runs | ForEach-Object AllocatedMB))
            Gen2Collections  = Get-Median ([double[]]($runs | ForEach-Object Gen2Collections))
            Manifest         = ($runs | ForEach-Object Status | Select-Object -Unique) -join ', '
        }
    }
    $summary | Format-Table -AutoSize | Out-Host
    $summary
}
finally {
    Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
}

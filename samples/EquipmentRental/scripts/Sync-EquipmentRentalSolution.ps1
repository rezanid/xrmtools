#Requires -Version 7.5
<#
.SYNOPSIS
    Exports the EquipmentRental solution from Dataverse and unpacks it into solution/src with PAC CLI.

.DESCRIPTION
    Use after changing the schema in the maker portal (or with New-EquipmentRentalSchema.ps1) to bring the change
    into source control. The script:

      1. Verifies the target environment and the XrmTools publisher.
      2. Exports the solution twice through the Web API ExportSolution action: unmanaged and managed.
      3. Runs `pac solution unpack --packagetype Both`, so the cdsproj can build either package offline.

    Exports go to artifacts/solution (git-ignored). PAC CLI is used only offline: it needs no authentication
    profile, so no secret is ever placed on a command line or in a PAC profile.

    Review the resulting diff before committing; it is the reviewable record of the schema change.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/Sync-EquipmentRentalSolution.ps1 -EnvironmentUrl https://contoso.crm.dynamics.com/ -OrganizationId <guid>
#>
[CmdletBinding()]
param(
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection,
    [string] $SolutionUniqueName = 'EquipmentRental',
    # Unpack into this folder instead of solution/src, for example to compare an environment with source control.
    [string] $OutputFolder
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1') -Force

$sample = Split-Path -Parent $PSScriptRoot
if (-not $OutputFolder) { $OutputFolder = Join-Path $sample 'solution\src' }
if (-not (Get-Command pac -ErrorAction SilentlyContinue)) { throw 'PAC CLI was not found. Install it with: dotnet tool install --global Microsoft.PowerApps.CLI.Tool' }

$parameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @parameters
[void](Assert-EquipmentRentalPublisher $target)
$solution = Get-EquipmentRentalSolution $target $SolutionUniqueName
if (-not $solution) { throw "Solution $SolutionUniqueName does not exist in $($target.Url)." }
if ($solution.ismanaged) { throw "Solution $SolutionUniqueName is managed in $($target.Url); export it from its development environment." }
Write-Host "Exporting $SolutionUniqueName $($solution.version) from $($target.FriendlyName) ($($target.Url))"

$exports = Join-Path $sample "artifacts\solution\export-$([DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ'))"
New-Item -ItemType Directory -Path $exports -Force | Out-Null
$unmanagedZip = Join-Path $exports "$SolutionUniqueName.zip"
foreach ($managed in $false, $true) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $result = Invoke-ErWebApi $target 'ExportSolution' -Method POST -Body ([ordered]@{ SolutionName = $SolutionUniqueName; Managed = $managed })
    $path = if ($managed) { Join-Path $exports "$($SolutionUniqueName)_managed.zip" } else { $unmanagedZip }
    [IO.File]::WriteAllBytes($path, [Convert]::FromBase64String($result.ExportSolutionFile))
    Write-Host ("  exported {0} ({1:N0} KB, {2:N1} s)" -f (Split-Path -Leaf $path), ((Get-Item $path).Length / 1KB), $watch.Elapsed.TotalSeconds)
}

& pac solution unpack --zipfile $unmanagedZip --folder $OutputFolder --packagetype Both --allowDelete true --allowWrite true --clobber true --errorlevel Warning
if ($LASTEXITCODE -ne 0) { throw "pac solution unpack failed with exit code $LASTEXITCODE." }
Write-Host "Unpacked into $OutputFolder"

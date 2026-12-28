#Requires -Version 7.5
<#
.SYNOPSIS
    Builds the source-controlled EquipmentRental solution and imports it into a verified Dataverse environment.

.DESCRIPTION
    1. Builds solution/EquipmentRental.cdsproj (dotnet build; offline, no credentials) unless -SkipBuild.
    2. Verifies the target environment and the XrmTools publisher.
    3. Refuses incompatible imports: an unmanaged package over a managed solution, or the reverse.
    4. Imports through the Web API ImportSolutionAsync action and waits for the system job and import job.
    5. Publishes only the solution's own tables and choices (never PublishAllXml, which would publish unrelated
       pending customizations of other makers).
    6. Waits until every alternate key index in the solution is Active and reports the solution version.

    Importing the same unmanaged package again is safe; Dataverse reapplies identical definitions.

.EXAMPLE
    pwsh ./samples/EquipmentRental/scripts/Deploy-EquipmentRentalSolution.ps1 -EnvironmentUrl https://contoso.crm.dynamics.com/ -OrganizationId <guid>
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection,
    [ValidateSet('Unmanaged', 'Managed')][string] $PackageType = 'Unmanaged',
    [ValidateSet('Debug', 'Release')][string] $Configuration = 'Release',
    # Import this package instead of building one.
    [string] $Path,
    [switch] $SkipBuild
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1') -Force

$sample = Split-Path -Parent $PSScriptRoot
$project = Join-Path $sample 'solution\EquipmentRental.cdsproj'
[xml]$manifest = Get-Content -Raw -LiteralPath (Join-Path $sample 'solution\src\Other\Solution.xml')
$uniqueName = $manifest.ImportExportXml.SolutionManifest.UniqueName
$version = $manifest.ImportExportXml.SolutionManifest.Version

if (-not $Path) {
    if (-not $SkipBuild) {
        & dotnet build $project -c $Configuration --nologo -v quiet
        if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }
    }
    $file = if ($PackageType -eq 'Managed') { "$($uniqueName)_managed.zip" } else { "$uniqueName.zip" }
    $Path = Join-Path $sample "solution\bin\$Configuration\$file"
}
if (-not (Test-Path -LiteralPath $Path)) { throw "Solution package '$Path' was not found." }

$parameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @parameters
[void](Assert-EquipmentRentalPublisher $target)
$existing = Get-EquipmentRentalSolution $target $uniqueName
if ($existing -and [bool]$existing.ismanaged -ne ($PackageType -eq 'Managed')) {
    $kind = if ($existing.ismanaged) { 'managed' } else { 'unmanaged' }
    throw "Solution $uniqueName is $kind in $($target.Url); refusing to import a $($PackageType.ToLowerInvariant()) package over it."
}
$from = if ($existing) { $existing.version } else { 'not installed' }
Write-Host "Target: $($target.FriendlyName) ($($target.Url)); $uniqueName $from -> $version ($PackageType)"

if (-not $PSCmdlet.ShouldProcess("$($target.Url)", "Import $uniqueName $version ($PackageType) from $Path")) { return }

$watch = [Diagnostics.Stopwatch]::StartNew()
$importJobId = [guid]::NewGuid()
$response = Invoke-ErWebApi $target 'ImportSolutionAsync' -Method POST -Body ([ordered]@{
        CustomizationFile                = [Convert]::ToBase64String([IO.File]::ReadAllBytes($Path))
        OverwriteUnmanagedCustomizations = $false
        PublishWorkflows                 = $true
        ConvertToManaged                 = $false
        ImportJobId                      = $importJobId
    })
[void](Wait-ErAsyncOperation $target ([guid]$response.AsyncOperationId))
$job = Invoke-ErWebApi $target "importjobs($importJobId)?`$select=progress,completedon,data"
[xml]$result = $job.data
$failures = @($result.SelectNodes("//*[@result='failure']"))
if ($failures.Count) {
    $details = ($failures | Select-Object -First 5 | ForEach-Object { "$($_.LocalName) $($_.GetAttribute('name')): $($_.GetAttribute('errortext'))" }) -join '; '
    throw "Import of $uniqueName reported $($failures.Count) failure(s): $details"
}
Write-Host ("  imported in {0:N0} s (import job {1})" -f $watch.Elapsed.TotalSeconds, $importJobId)

# Publish the solution's own tables and choices. Root component types: 1 = table, 9 = choice.
$roots = @($manifest.ImportExportXml.SolutionManifest.RootComponents.RootComponent)
$entities = @($roots | Where-Object { $_.type -eq '1' } | ForEach-Object { "<entity>$($_.schemaName.ToLowerInvariant())</entity>" }) -join ''
$optionSets = @($roots | Where-Object { $_.type -eq '9' } | ForEach-Object { "<optionset>$($_.schemaName.ToLowerInvariant())</optionset>" }) -join ''
if ($PackageType -eq 'Unmanaged') {
    Invoke-ErWebApi $target 'PublishXml' -Method POST -Body @{ ParameterXml = "<importexportxml><entities>$entities</entities><optionsets>$optionSets</optionsets></importexportxml>" } | Out-Null
    Write-Host '  published solution tables and choices'
}

$tables = @($roots | Where-Object { $_.type -eq '1' -and $_.behavior -eq '0' } | ForEach-Object { $_.schemaName.ToLowerInvariant() })
$deadline = [DateTime]::UtcNow.AddMinutes(30)
while ($true) {
    $keys = foreach ($table in $tables) {
        foreach ($key in (Invoke-ErWebApi $target "EntityDefinitions(LogicalName='$table')/Keys?`$select=SchemaName,EntityKeyIndexStatus").value) {
            [pscustomobject]@{ Key = "$table.$($key.SchemaName)"; Status = $key.EntityKeyIndexStatus }
        }
    }
    $failed = @($keys | Where-Object Status -EQ 'Failed')
    if ($failed) { throw "Alternate key index failed: $(($failed | ForEach-Object { $_.Key }) -join ', ')" }
    $pending = @($keys | Where-Object Status -NE 'Active')
    if (-not $pending) { break }
    if ([DateTime]::UtcNow -gt $deadline) { throw "Alternate key indexes are still pending: $(($pending | ForEach-Object { "$($_.Key)=$($_.Status)" }) -join ', ')" }
    Start-Sleep -Seconds 15
}
$installed = Get-EquipmentRentalSolution $target $uniqueName
Write-Host "$uniqueName $($installed.version) is installed; $(@($keys).Count) alternate key indexes are Active."

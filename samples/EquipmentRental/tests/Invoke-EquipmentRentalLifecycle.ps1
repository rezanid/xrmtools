#Requires -Version 7.5
<#
.SYNOPSIS
    Runs the Minimal fixture lifecycle against a verified sandbox and checks that unrelated data is untouched.

.DESCRIPTION
    Each step runs the real script in a fresh PowerShell process, exactly as a developer would:

      1. Dry run against the empty fixture (Publish -WhatIf): reads only.
      2. Provision Minimal (Publish).
      3. Verify against the committed manifest (Test).
      4. Re-run: the plan is empty and no request other than GET is sent; the stamp is not rewritten.
         4b. Drift: one fixture rental is edited directly; Test fails, Publish repairs exactly that row, Test passes.
      5. Interruption: cleanup, then a Publish process is stopped (Stop-Process) as soon as the rental upsert stage
         starts. The stamp stays incomplete and Test fails; the next Publish converges and Test passes.
      6. Scoped cleanup (Remove), then checks that no fixture rows, pairs or stamp remain.
      7. Reprovision Minimal (Publish, then Test), leaving it in place for the live tests.

    Before step 1 and after steps 6 and 7, the harness snapshots everything provisioning must not touch: every
    account and contact outside the fixture (ID and modifiedon), foreign rows in the sample's custom tables,
    the solution list (unique name, version, modifiedon) and the component count of XrmToolsIntegration. The
    snapshots must be identical.

    Step logs and run reports are written to artifacts/lifecycle/<timestamp> (git-ignored). They contain no
    credentials or row contents beyond fixture keys.

.EXAMPLE
    pwsh ./samples/EquipmentRental/tests/Invoke-EquipmentRentalLifecycle.ps1 -PSDataverseModulePath C:\builds\PSDataverse `
        -EnvironmentUrl https://contoso.crm.dynamics.com/ -OrganizationId <guid>
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $PSDataverseModulePath,
    [string] $SettingsPath,
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$sample = Split-Path -Parent $PSScriptRoot
$scripts = Join-Path $sample 'scripts'
Import-Module (Join-Path $scripts 'EquipmentRental.Data.psm1')
Import-Module (Join-Path $scripts 'EquipmentRental.Target.psm1')
Import-Module (Join-Path $scripts 'EquipmentRental.Provisioning.psm1')
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $sample "artifacts\lifecycle\$([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss'))" }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null

$psDataverse = Import-EquipmentRentalPSDataverse -ModulePath $PSDataverseModulePath
$connectParameters = @{ EnvironmentUrl = $EnvironmentUrl }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $connectParameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @connectParameters
$common = @('-PSDataverseModulePath', $PSDataverseModulePath, '-EnvironmentUrl', $target.Url, '-OrganizationId', "$($target.OrganizationId)")
if ($SettingsPath) { $common += '-SettingsPath', $SettingsPath }
Write-Host "Lifecycle on $($target.FriendlyName) ($($target.Url)) with PSDataverse $($psDataverse.Version); logs in $OutputDirectory"

$directory = Join-Path $sample 'artifacts\data\minimal'
[void](New-EquipmentRentalDataset -Dataset minimal -OutputDirectory $directory)
$model = Get-EquipmentRentalProvisioningModel
$index = Get-EquipmentRentalDatasetIndex -Model $model -DatasetDirectory $directory
$results = [Collections.Generic.List[object]]::new()
$failures = [Collections.Generic.List[string]]::new()

function Assert-Step([string] $Step, [bool] $Condition, [string] $Message) {
    $results.Add([pscustomobject]@{ Step = $Step; Check = $Message; Passed = $Condition })
    Write-Host ("  [{0}] {1}" -f $(if ($Condition) { 'ok' } else { 'FAIL' }), $Message)
    if (-not $Condition) { $failures.Add("$($Step): $Message") }
}

# Runs a sample script in a new process. -StopOnLine stops the process (Stop-Process -Id) when a matching line
# appears, which simulates an interrupted run at a precise stage.
function Invoke-Step([string] $Name, [string] $Script, [string[]] $Arguments, [string] $StopOnLine) {
    $log = Join-Path $OutputDirectory "$Name.log"
    $report = Join-Path $OutputDirectory "$Name.json"
    $argumentList = @('-NoProfile', '-NonInteractive', '-File', (Join-Path $scripts $Script)) + $Arguments
    if ($Script -ne 'Test-EquipmentRentalData.ps1') { $argumentList += '-ReportPath', $report }
    $info = [Diagnostics.ProcessStartInfo]::new((Get-Process -Id $PID).Path)
    foreach ($argument in $argumentList) { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($info)
    $errorTask = $process.StandardError.ReadToEndAsync()
    $lines = [Collections.Generic.List[string]]::new()
    $stopped = $false
    while ($null -ne ($line = $process.StandardOutput.ReadLine())) {
        $lines.Add($line)
        if ($StopOnLine -and -not $stopped -and $line -match $StopOnLine) {
            Stop-Process -Id $process.Id -Force
            $stopped = $true
            $lines.Add("[lifecycle] process $($process.Id) stopped at: $($line.Trim())")
        }
    }
    $process.WaitForExit()
    $stderr = $errorTask.GetAwaiter().GetResult()
    $lines | Set-Content -LiteralPath $log -Encoding utf8
    if ($stderr) { Add-Content -LiteralPath $log -Value "--- stderr ---`n$stderr" -Encoding utf8 }
    $parsed = if (Test-Path -LiteralPath $report) { Get-Content -Raw -LiteralPath $report | ConvertFrom-Json } else { $null }
    Write-Host ("  {0}: exit {1} in {2:N1} s{3}" -f $Name, $process.ExitCode, $watch.Elapsed.TotalSeconds, $(if ($parsed) { ", result $($parsed.result), $($parsed.plannedWrites) planned write(s)" } else { '' }))
    [pscustomobject]@{ Name = $Name; ExitCode = $process.ExitCode; Seconds = [Math]::Round($watch.Elapsed.TotalSeconds, 1); Output = $lines; Report = $parsed; Stopped = $stopped }
}

function Get-UnrelatedSnapshot {
    $entries = [Collections.Generic.List[string]]::new()
    foreach ($table in $model.Tables.Values) {
        $uri = "$($table.EntitySet)?`$select=$($table.Id),modifiedon"
        while ($uri) {
            $page = Invoke-ErWebApi $target $uri -Headers @{ Prefer = 'odata.maxpagesize=5000' }
            foreach ($row in $page.value) {
                $id = ([string]$row.($table.Id)).ToLowerInvariant()
                if (-not $index.Keys[$table.Name].ContainsKey($id)) { $entries.Add("$($table.Name)|$id|$($row.modifiedon)") }
            }
            $next = $page.PSObject.Properties['@odata.nextLink']
            $uri = if ($next) { $next.Value } else { $null }
        }
    }
    foreach ($solution in (Invoke-ErWebApi $target 'solutions?$select=uniquename,version,modifiedon').value) {
        $entries.Add("solution|$($solution.uniquename)|$($solution.version)|$($solution.modifiedon)")
    }
    $integration = Get-EquipmentRentalSolution $target 'XrmToolsIntegration'
    if ($integration) {
        $components = @((Invoke-ErWebApi $target "solutioncomponents?`$select=solutioncomponentid&`$filter=_solutionid_value eq $($integration.solutionid)").value).Count
        $entries.Add("XrmToolsIntegration|components|$components")
    }
    $entries.Sort([StringComparer]::Ordinal)
    , $entries.ToArray()
}

function Compare-Snapshot([string] $Step, [string[]] $Before, [string[]] $After) {
    $difference = @(Compare-Object $Before $After)
    Assert-Step $Step ($difference.Count -eq 0) "unrelated data unchanged ($($Before.Count) records: non-fixture accounts and contacts, foreign custom-table rows, solutions, XrmToolsIntegration components)"
    $difference | Select-Object -First 10 | ForEach-Object { Write-Host "      $($_.SideIndicator) $($_.InputObject)" }
}

function Get-Stamp { (Get-EquipmentRentalFixtureStamp $target).Value }
function Get-NonGetCount($Step) { @($Step.Output | Where-Object { $_ -match '^\s+> ' }).Count }

# Later phases build on earlier ones; stop at the first failed phase instead of acting on a broken fixture.
function Stop-OnFailure {
    if ($failures.Count -eq 0) { return }
    $results | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'lifecycle.json') -Encoding utf8
    Write-Host ("Lifecycle stopped: {0} check(s), {1} failed; logs in {2}" -f $results.Count, $failures.Count, $OutputDirectory)
    $failures | ForEach-Object { Write-Host "  x $_" }
    exit 1
}

# Baseline
$baseline = Get-UnrelatedSnapshot
$preexistingContacts = @($baseline | Where-Object { $_ -like 'contact|*' }).Count
Write-Host "Baseline: $($baseline.Count) unrelated records ($preexistingContacts non-fixture contact(s))"
$initial = Invoke-Step '0-precheck' 'Remove-EquipmentRentalData.ps1' ($common + '-WhatIf')
Assert-Step '0' ($initial.ExitCode -eq 0) 'pre-check scan succeeds'
$emptyAtStart = $initial.Report -and $initial.Report.result -eq 'unchanged'
Assert-Step '0' $emptyAtStart 'the fixture is empty at the start (no fixture rows, pairs or stamp)'

Stop-OnFailure
Write-Host '1. Dry run against the empty fixture'
$step = Invoke-Step '1-dry-run' 'Publish-EquipmentRentalData.ps1' ($common + '-WhatIf')
Assert-Step '1' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'dry-run') 'dry run completes without writing'
Assert-Step '1' ($step.Report.plannedWrites -eq 178) "dry run plans 178 writes (129 rows, 22 states, 4 primary contacts, 23 pairs); planned $($step.Report.plannedWrites)"
Assert-Step '1' ($null -eq (Get-Stamp)) 'no stamp was written'

Stop-OnFailure
Write-Host '2. Provision Minimal'
$step = Invoke-Step '2-provision' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '2' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'provisioned') 'provisioning completes and verifies'
$stamp = Get-Stamp
Assert-Step '2' ($stamp -and $stamp['status'] -eq 'complete' -and $stamp['dataset'] -eq 'minimal') 'stamp is complete for minimal'

Stop-OnFailure
Write-Host '3. Verify against the committed manifest'
$step = Invoke-Step '3-verify' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '3' ($step.ExitCode -eq 0) 'Test-EquipmentRentalData passes'

Stop-OnFailure
Write-Host '4. Re-run (idempotency)'
$before = Get-Stamp
$step = Invoke-Step '4-rerun' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '4' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'unchanged' -and $step.Report.plannedWrites -eq 0) 're-run plans 0 writes and reports unchanged'
Assert-Step '4' ((Get-NonGetCount $step) -eq 0) 're-run runs no write stage'
Assert-Step '4' ((Get-Stamp)['runId'] -eq $before['runId']) 'stamp is not rewritten'

Stop-OnFailure
Write-Host '4b. Drift on one fixture row'
$rentalId = New-EquipmentRentalId 'xrmt_rental' 'R-C001'
Invoke-ErWebApi $target "xrmt_rentals($rentalId)" -Method PATCH -Body @{ xrmt_notes = 'Edited outside provisioning (lifecycle drift check).' } -Headers @{ 'If-Match' = '*' } | Out-Null
$step = Invoke-Step '4b-verify-drift' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '4b' ($step.ExitCode -ne 0 -and ($step.Output -match 'pending: xrmt_rental Update 1')) 'Test detects the edited row'
$step = Invoke-Step '4b-repair' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '4b' ($step.ExitCode -eq 0 -and $step.Report.plannedWrites -eq 1) "Publish repairs exactly one row (planned $($step.Report.plannedWrites))"
$step = Invoke-Step '4b-verify' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '4b' ($step.ExitCode -eq 0) 'Test passes after the repair'

Stop-OnFailure
Write-Host '5. Interrupted run and recovery'
$step = Invoke-Step '5-cleanup' 'Remove-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '5' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'removed') 'cleanup before the interruption succeeds'
$step = Invoke-Step '5-interrupted' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false') -StopOnLine '^\s+> Upsert xrmt_rental '
Assert-Step '5' $step.Stopped 'provisioning process was stopped when the rental upsert stage started'
$stamp = Get-Stamp
Assert-Step '5' ($stamp -and $stamp['status'] -eq 'incomplete') "stamp is incomplete after the interruption (status $(if ($stamp) { $stamp['status'] } else { 'none' }))"
$step = Invoke-Step '5-verify-interrupted' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '5' ($step.ExitCode -ne 0) 'Test fails closed on the partial fixture'
$step = Invoke-Step '5-recover' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '5' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'provisioned') "re-run converges ($($step.Report.plannedWrites) remaining write(s))"
$step = Invoke-Step '5-verify' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '5' ($step.ExitCode -eq 0) 'Test passes after recovery'

Stop-OnFailure
Write-Host '6. Scoped cleanup'
$step = Invoke-Step '6-cleanup-dry-run' 'Remove-EquipmentRentalData.ps1' ($common + '-WhatIf')
Assert-Step '6' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'dry-run' -and $step.Report.plannedWrites -eq 152) "cleanup dry run plans 152 removals (129 rows, 23 pairs); planned $($step.Report.plannedWrites)"
$step = Invoke-Step '6-cleanup' 'Remove-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '6' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'removed') 'cleanup removes the fixture and verifies'
Assert-Step '6' ($null -eq (Get-Stamp)) 'stamp value is removed'
$step = Invoke-Step '6-verify-empty' 'Remove-EquipmentRentalData.ps1' ($common + '-WhatIf')
Assert-Step '6' ($step.Report.result -eq 'unchanged') 'no fixture rows, pairs or stamp remain'
Compare-Snapshot '6' $baseline (Get-UnrelatedSnapshot)

Stop-OnFailure
Write-Host '7. Reprovision Minimal'
$step = Invoke-Step '7-provision' 'Publish-EquipmentRentalData.ps1' ($common + '-Confirm:$false')
Assert-Step '7' ($step.ExitCode -eq 0 -and $step.Report.result -eq 'provisioned') 'reprovisioning completes and verifies'
$step = Invoke-Step '7-verify' 'Test-EquipmentRentalData.ps1' $common
Assert-Step '7' ($step.ExitCode -eq 0) 'Test passes; Minimal is left in place'
Compare-Snapshot '7' $baseline (Get-UnrelatedSnapshot)

$results | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'lifecycle.json') -Encoding utf8
Write-Host ("Lifecycle: {0} check(s), {1} failed" -f $results.Count, $failures.Count)
if ($failures.Count) { $failures | ForEach-Object { Write-Host "  x $_" }; exit 1 }

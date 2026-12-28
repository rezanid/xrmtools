#Requires -Version 7.5
<#
.SYNOPSIS
    Narrow integration spikes that check the provisioning assumptions of the Equipment Rental design against a real
    environment, using only temporary fixture-owned rows that are deleted again.

.DESCRIPTION
    Every row this script writes has a natural key containing "SPIKE" (outside every dataset) and the fixture ID
    UUIDv5("<table>:<key>"), so it is recognisable as fixture-owned. Cleanup runs in a finally block, children first,
    and the script finally verifies that none of the rows remain.

    Checks:
      - Upsert (PATCH by deterministic ID) creates, and a second identical upsert succeeds.
      - overriddencreatedon is honoured by an upsert that creates.
      - Inactive state and custom status reasons in the create payload.
      - UpsertMultiple with client-supplied IDs on account, contact and a custom table (PSDataverse).
      - Calculated columns: DIFFINDAYS across the European and US daylight-saving changes and late UTC evenings,
        and quantity x rate x days.
      - Customer lookup binding to account and contact.
      - Composite alternate key containing a lookup; alternate key containing an apostrophe.
      - Case-insensitive alternate key collision (an ownership Conflict).
      - Re-associating an existing N:N pair.
      - Restrict and parental (cascade) delete.
      - Hierarchy queries (Under) on the category hierarchy.
      - Provisioning write path: text with leading/trailing spaces and LF, clearing lookups (a null @odata.bind is
        rejected; DELETE .../$ref works), UpsertMultiple with inactive state on create, and updating inactive rows.

    Results are written as objects and, with -ResultPath, as JSON. Values printed are fixture values only.
#>
[CmdletBinding(SupportsShouldProcess, ConfirmImpact = 'High')]
param(
    [string] $EnvironmentUrl,
    [guid] $OrganizationId,
    [object] $Connection,
    [string] $ResultPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
$scripts = Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts'
Import-Module (Join-Path $scripts 'EquipmentRental.Target.psm1') -Force
Import-Module (Join-Path $scripts 'EquipmentRental.Data.psm1') -Force

$parameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @parameters
[void](Assert-EquipmentRentalPublisher $target)
if (-not (Get-EquipmentRentalSolution $target)) { throw 'The EquipmentRental solution is not installed in the target.' }
if (-not $PSCmdlet.ShouldProcess($target.Url, 'Create, verify and delete temporary SPIKE rows')) { return }

$results = [Collections.Generic.List[object]]::new()
function Id([string] $Table, [string] $Key) { [guid](New-EquipmentRentalId $Table $Key) }
function Api([string] $Uri, [string] $Method = 'GET', [object] $Body, [hashtable] $Headers) {
    Invoke-ErWebApi $target $Uri -Method $Method -Body $Body -Headers $Headers
}
function Check([string] $Name, [string] $Expected, [scriptblock] $Action) {
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try { $observed = [string](& $Action) }
    catch { $observed = 'ERROR: ' + ($_.Exception.Message -replace '\s+', ' ').Substring(0, [Math]::Min(300, ($_.Exception.Message -replace '\s+', ' ').Length)) }
    $result = [pscustomobject]@{ Check = $Name; Expected = $Expected; Observed = $observed; Match = $observed -like $Expected; Ms = $watch.ElapsedMilliseconds }
    $results.Add($result)
    $mark = if ($result.Match) { 'ok  ' } else { 'DIFF' }
    Write-Host "  [$mark] $Name -> $observed"
}

# Rows created by this run, in creation order, for cleanup.
$rows = [Collections.Generic.List[object]]::new()
function Track([string] $EntitySet, [guid] $Id) { $rows.Add([pscustomobject]@{ EntitySet = $EntitySet; Id = $Id }) }

$catRoot = Id xrmt_equipmentcategory 'CAT-SPIKE'
$catChild = Id xrmt_equipmentcategory 'CAT-SPIKE-CHILD'
$location = Id xrmt_location 'LOC-SPIKE'
$tag = Id xrmt_tag 'Spike tag'
$tag2 = Id xrmt_tag 'Spike tag two'
$account = Id account 'ER-A-SPIKE'
$contact = Id contact 'spike.contact@equipmentrental.example'
$equipment = Id xrmt_equipment 'EQ-SPIKE'
$equipmentQuote = Id xrmt_equipment "O'SPIKE-01"
$equipmentRetired = Id xrmt_equipment 'EQ-SPIKE-RETIRED'
$rentalEu = Id xrmt_rental 'R-SPIKE-EU'
$rentalUs = Id xrmt_rental 'R-SPIKE-US'
$rentalLate = Id xrmt_rental 'R-SPIKE-LATE'
$rentalCancelled = Id xrmt_rental 'R-SPIKE-CANCELLED'
$rentalOnRent = Id xrmt_rental 'R-SPIKE-ONRENT'

function Equipment([string] $Key, [hashtable] $Extra = @{}) {
    $body = [ordered]@{
        xrmt_name = "Spike $Key"; xrmt_assettag = $Key; xrmt_condition = 128810002; xrmt_dailyrate = 10
        'xrmt_CategoryId@odata.bind' = "/xrmt_equipmentcategories($catChild)"
    }
    foreach ($k in $Extra.Keys) { $body[$k] = $Extra[$k] }
    $body
}
function Rental([string] $Number, [string] $Pickup, [string] $Due, [hashtable] $Extra = @{}) {
    $body = [ordered]@{
        xrmt_rentalnumber = $Number; xrmt_pickupon = $Pickup; xrmt_dueon = $Due
        'xrmt_CustomerId_account@odata.bind' = "/accounts($account)"
        'xrmt_PickupLocationId@odata.bind' = "/xrmt_locations($location)"
    }
    foreach ($k in $Extra.Keys) { if ($null -eq $Extra[$k]) { $body.Remove($k) } else { $body[$k] = $Extra[$k] } }
    $body
}
function Line([guid] $Rental, [string] $Number, [int] $LineNumber, [int] $Quantity, [decimal] $Rate) {
    [ordered]@{
        xrmt_name = "$Number/$LineNumber"; xrmt_linenumber = $LineNumber; xrmt_quantity = $Quantity; xrmt_dailyrate = $Rate
        'xrmt_RentalId@odata.bind' = "/xrmt_rentals($Rental)"; 'xrmt_EquipmentId@odata.bind' = "/xrmt_equipments($equipment)"
    }
}

Write-Host "Spikes against $($target.FriendlyName) ($($target.Url))"
try {
    # --- Upsert by deterministic ID, overriddencreatedon, hierarchy ---------------------------------------------
    Track xrmt_equipmentcategories $catRoot
    Check 'Upsert by ID creates a row' '204' {
        (Invoke-ErWebApi $target "xrmt_equipmentcategories($catRoot)" -Method PATCH -Raw -Body ([ordered]@{
                xrmt_name = 'Spike root'; xrmt_code = 'CAT-SPIKE'; overriddencreatedon = '2025-01-15T09:00:00Z' })).StatusCode.value__
    }
    Check 'overriddencreatedon honoured by an upsert that creates' '2025-01-15T09:00:00Z' {
        (Api "xrmt_equipmentcategories($catRoot)?`$select=createdon").createdon
    }
    Check 'Second identical upsert succeeds (idempotent)' '204' {
        (Invoke-ErWebApi $target "xrmt_equipmentcategories($catRoot)" -Method PATCH -Raw -Body ([ordered]@{
                xrmt_name = 'Spike root'; xrmt_code = 'CAT-SPIKE'; overriddencreatedon = '2025-01-15T09:00:00Z' })).StatusCode.value__
    }
    Check 'overriddencreatedon on an update leaves createdon unchanged' '2025-01-15T09:00:00Z' {
        Api "xrmt_equipmentcategories($catRoot)" PATCH ([ordered]@{ overriddencreatedon = '2020-01-01T00:00:00Z' }) | Out-Null
        (Api "xrmt_equipmentcategories($catRoot)?`$select=createdon").createdon
    }
    Track xrmt_equipmentcategories $catChild
    Api "xrmt_equipmentcategories($catChild)" PATCH ([ordered]@{
            xrmt_name = 'Spike child'; xrmt_code = 'CAT-SPIKE-CHILD'; 'xrmt_ParentCategoryId@odata.bind' = "/xrmt_equipmentcategories($catRoot)" }) | Out-Null
    Check 'Hierarchy: Under(root) returns the child' 'CAT-SPIKE-CHILD' {
        @((Api "xrmt_equipmentcategories?`$select=xrmt_code&`$filter=Microsoft.Dynamics.CRM.Under(PropertyName='xrmt_equipmentcategoryid',PropertyValue='$catRoot')").value | ForEach-Object { $_.xrmt_code }) -join ','
    }
    Track xrmt_locations $location
    Api "xrmt_locations($location)" PATCH ([ordered]@{ xrmt_name = 'Spike depot'; xrmt_code = 'LOC-SPIKE'; xrmt_locationtype = 128810005; xrmt_latitude = -33.868820; xrmt_longitude = 151.209296 }) | Out-Null
    Check 'Decimal(6) round trip, negative value (raw JSON)' '"xrmt_latitude":-33.868820*' {
        [regex]::Match((Invoke-ErWebApi $target "xrmt_locations($location)?`$select=xrmt_latitude" -Raw).Content, '"xrmt_latitude":[^,}]*').Value
    }

    # --- UpsertMultiple with client IDs (PSDataverse) --------------------------------------------------------------
    Check 'Bulk messages supported on xrmt_tag (UpsertMultiple)' 'True' { Test-DataverseBulkOperationSupport xrmt_tag -Operation UpsertMultiple -Connection $target.Connection }
    Track xrmt_tags $tag; Track xrmt_tags $tag2
    $tagRows = @(
        [ordered]@{ xrmt_tagid = "$tag"; xrmt_name = 'Spike tag'; xrmt_color = '#112233'; overriddencreatedon = '2025-02-01T09:00:00Z' }
        [ordered]@{ xrmt_tagid = "$tag2"; xrmt_name = 'Spike tag two'; overriddencreatedon = '2025-02-01T09:00:00Z' }
    )
    Check 'UpsertMultiple creates custom-table rows with client IDs' '2' {
        $null = Invoke-DataverseUpsertMultiple -TableSetName xrmt_tags -TableLogicalName xrmt_tag -Rows $tagRows -Connection $target.Connection
        @((Api "xrmt_tags?`$select=xrmt_tagid&`$filter=xrmt_tagid eq $tag or xrmt_tagid eq $tag2").value).Count
    }
    Check 'UpsertMultiple honours overriddencreatedon on create' '2025-02-01T09:00:00Z' { (Api "xrmt_tags($tag)?`$select=createdon").createdon }
    Check 'UpsertMultiple again (update path) succeeds' '#445566' {
        $tagRows[0].xrmt_color = '#445566'
        $null = Invoke-DataverseUpsertMultiple -TableSetName xrmt_tags -TableLogicalName xrmt_tag -Rows $tagRows -Connection $target.Connection
        (Api "xrmt_tags($tag)?`$select=xrmt_color").xrmt_color
    }
    Track accounts $account
    Check 'UpsertMultiple creates an account with a client ID' 'ER-A-SPIKE' {
        $null = Invoke-DataverseUpsertMultiple -TableSetName accounts -TableLogicalName account -Rows @([ordered]@{ accountid = "$account"; name = 'Spike Account'; accountnumber = 'ER-A-SPIKE'; xrmt_customertier = 128810002 }) -Connection $target.Connection
        (Api "accounts($account)?`$select=accountnumber").accountnumber
    }
    Track contacts $contact
    Check 'UpsertMultiple creates a contact with a client ID and parent account' "$account" {
        $null = Invoke-DataverseUpsertMultiple -TableSetName contacts -TableLogicalName contact -Rows @([ordered]@{
                contactid = "$contact"; firstname = 'Spike'; lastname = 'Contact'; emailaddress1 = 'spike.contact@equipmentrental.example'
                'parentcustomerid_account@odata.bind' = "/accounts($account)" }) -Connection $target.Connection
        (Api "contacts($contact)?`$select=_parentcustomerid_value")._parentcustomerid_value
    }

    # --- Alternate keys -------------------------------------------------------------------------------------------
    Check 'Case-only duplicate of an alternate key is rejected (Conflict)' 'ERROR:*' {
        $other = Id xrmt_tag 'SPIKE TAG'
        Track xrmt_tags $other
        Api "xrmt_tags($other)" PATCH ([ordered]@{ xrmt_name = 'SPIKE TAG' }) | Out-Null
        'created'
    }
    Track xrmt_equipments $equipment
    Api "xrmt_equipments($equipment)" PATCH (Equipment 'EQ-SPIKE' @{ xrmt_requirements = '128810000,128810003'; xrmt_purchasedate = '2024-02-29'; xrmt_nextserviceon = '2026-03-29T01:30:00Z' }) | Out-Null
    Check 'Multi-select choice round trip' '128810000,128810003' { (Api "xrmt_equipments($equipment)?`$select=xrmt_requirements").xrmt_requirements }
    Check 'Date-only round trip (leap day)' '2024-02-29' { (Api "xrmt_equipments($equipment)?`$select=xrmt_purchasedate").xrmt_purchasedate }
    Check 'Time-zone-independent round trip' '2026-03-29T01:30:00Z' { (Api "xrmt_equipments($equipment)?`$select=xrmt_nextserviceon").xrmt_nextserviceon }
    Track xrmt_equipments $equipmentQuote
    Api "xrmt_equipments($equipmentQuote)" PATCH (Equipment "O'SPIKE-01") | Out-Null
    Check 'Alternate key with an apostrophe (escaped as two quotes)' "$equipmentQuote" {
        (Api "xrmt_equipments(xrmt_assettag='O''SPIKE-01')?`$select=xrmt_equipmentid").xrmt_equipmentid
    }

    # --- State and status reasons on create --------------------------------------------------------------------------
    Track xrmt_equipments $equipmentRetired
    Check 'Create with inactive state in the payload is rejected' 'ERROR:*not a valid status code*' {
        Api "xrmt_equipments($equipmentRetired)" PATCH (Equipment 'EQ-SPIKE-RETIRED' @{ statecode = 1; statuscode = 2 }) | Out-Null; 'created'
    }
    Check 'Create active, then update to inactive (Retired)' '1/2' {
        Api "xrmt_equipments($equipmentRetired)" PATCH (Equipment 'EQ-SPIKE-RETIRED') | Out-Null
        Api "xrmt_equipments($equipmentRetired)" PATCH ([ordered]@{ statecode = 1; statuscode = 2 }) | Out-Null
        $row = Api "xrmt_equipments($equipmentRetired)?`$select=statecode,statuscode"; "$($row.statecode)/$($row.statuscode)"
    }
    Check 'Upsert of an inactive row with unchanged state succeeds (re-run)' '1/2' {
        Api "xrmt_equipments($equipmentRetired)" PATCH (Equipment 'EQ-SPIKE-RETIRED' @{ statecode = 1; statuscode = 2 }) | Out-Null
        $row = Api "xrmt_equipments($equipmentRetired)?`$select=statecode,statuscode"; "$($row.statecode)/$($row.statuscode)"
    }
    Track xrmt_rentals $rentalCancelled
    Check 'Create active, then update to inactive custom reason (Cancelled)' '1/128810002' {
        Api "xrmt_rentals($rentalCancelled)" PATCH (Rental 'R-SPIKE-CANCELLED' '2025-05-01T10:00:00Z' '2025-05-03T10:00:00Z') | Out-Null
        Api "xrmt_rentals($rentalCancelled)" PATCH ([ordered]@{ statecode = 1; statuscode = 128810002 }) | Out-Null
        $row = Api "xrmt_rentals($rentalCancelled)?`$select=statecode,statuscode"; "$($row.statecode)/$($row.statuscode)"
    }
    Track xrmt_rentals $rentalOnRent
    Check 'Create with active custom reason (On rent)' '0/128810001' {
        Api "xrmt_rentals($rentalOnRent)" PATCH (Rental 'R-SPIKE-ONRENT' '2025-12-30T10:00:00Z' '2026-01-05T10:00:00Z' @{
                statecode = 0; statuscode = 128810001; 'xrmt_CustomerId_contact@odata.bind' = "/contacts($contact)"; 'xrmt_CustomerId_account@odata.bind' = $null }) | Out-Null
        $row = Api "xrmt_rentals($rentalOnRent)?`$select=statecode,statuscode"; "$($row.statecode)/$($row.statuscode)"
    }
    Check 'Customer lookup bound to a contact' 'contact' {
        (Invoke-ErWebApi $target "xrmt_rentals($rentalOnRent)?`$select=_xrmt_customerid_value" -Headers @{ Prefer = 'odata.include-annotations="Microsoft.Dynamics.CRM.lookuplogicalname"' }).'_xrmt_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'
    }

    # --- Calculated columns -------------------------------------------------------------------------------------------
    $cases = @(
        @{ Id = $rentalEu; Number = 'R-SPIKE-EU'; Pickup = '2025-03-28T10:30:00Z'; Due = '2025-04-02T10:30:00Z'; Days = 5; Name = 'European DST change' }
        @{ Id = $rentalUs; Number = 'R-SPIKE-US'; Pickup = '2025-03-07T11:00:00Z'; Due = '2025-03-10T11:00:00Z'; Days = 3; Name = 'US DST change' }
        @{ Id = $rentalLate; Number = 'R-SPIKE-LATE'; Pickup = '2025-06-01T23:30:00Z'; Due = '2025-06-02T00:30:00Z'; Days = 1; Name = 'late UTC evening (UTC calendar days)' }
    )
    foreach ($case in $cases) {
        Track xrmt_rentals $case.Id
        Api "xrmt_rentals($($case.Id))" PATCH (Rental $case.Number $case.Pickup $case.Due) | Out-Null
        $lineId = Id xrmt_rentalline "$($case.Number)/1"
        Track xrmt_rentallines $lineId
        Api "xrmt_rentallines($lineId)" PATCH (Line $case.Id $case.Number 1 3 12.50) | Out-Null
        Check "xrmt_days across $($case.Name)" "$($case.Days)" { (Api "xrmt_rentallines($lineId)?`$select=xrmt_days").xrmt_days }
        Check "xrmt_linetotal across $($case.Name)" ('{0:0.00}' -f (3 * 12.50 * $case.Days)) {
            '{0:0.00}' -f [decimal](Api "xrmt_rentallines($lineId)?`$select=xrmt_linetotal").xrmt_linetotal
        }
    }
    Check 'Composite alternate key containing a lookup (_value syntax)' 'R-SPIKE-EU/1' {
        (Api "xrmt_rentallines(_xrmt_rentalid_value=$rentalEu,xrmt_linenumber=1)?`$select=xrmt_name").xrmt_name
    }

    # --- N:N ---------------------------------------------------------------------------------------------------------
    $ref = @{ '@odata.id' = "$($target.Url)api/data/v9.2/xrmt_tags($tag)" }
    Check 'Associate an equipment-tag pair' 'associated' { Api "xrmt_equipments($equipment)/xrmt_equipment_tag/`$ref" POST $ref | Out-Null; 'associated' }
    Check 'Associate the same pair again' '*' { Api "xrmt_equipments($equipment)/xrmt_equipment_tag/`$ref" POST $ref | Out-Null; 'no error (idempotent)' }
    Check 'Pair count after re-association' '1' { @((Api "xrmt_equipments($equipment)/xrmt_equipment_tag?`$select=xrmt_tagid").value).Count }

    # --- Provisioning write path (milestone 4A) ----------------------------------------------------------------------
    Check 'Text keeps leading/trailing spaces and LF' '"  Spike root  "|"line 1\nline 2"' {
        Api "xrmt_equipmentcategories($catRoot)" PATCH ([ordered]@{ xrmt_name = '  Spike root  '; xrmt_description = "line 1`nline 2" }) | Out-Null
        $row = Api "xrmt_equipmentcategories($catRoot)?`$select=xrmt_name,xrmt_description"
        (ConvertTo-Json $row.xrmt_name) + '|' + (ConvertTo-Json $row.xrmt_description)
    }
    Check 'PATCH with a null @odata.bind is rejected' 'ERROR:*0x80048d19*' {
        Api "xrmt_equipments($equipmentQuote)" PATCH ([ordered]@{ 'xrmt_HomeLocationId@odata.bind' = "/xrmt_locations($location)" }) | Out-Null
        Api "xrmt_equipments($equipmentQuote)" PATCH ([ordered]@{ 'xrmt_HomeLocationId@odata.bind' = $null }) | Out-Null
        'accepted'
    }
    Check 'UpsertMultiple with a null @odata.bind is rejected' 'ERROR:*0x80048d19*' {
        $null = Invoke-DataverseUpsertMultiple -TableSetName xrmt_equipments -TableLogicalName xrmt_equipment -Connection $target.Connection -ErrorAction Stop -Rows @(
            [ordered]@{ xrmt_equipmentid = "$equipmentQuote"; xrmt_name = "Spike O'SPIKE-01"; 'xrmt_HomeLocationId@odata.bind' = $null })
        'accepted'
    }
    Check 'DELETE <navigation>/$ref clears a lookup' '<null>' {
        Api "xrmt_equipments($equipmentQuote)/xrmt_HomeLocationId/`$ref" DELETE | Out-Null
        $value = (Api "xrmt_equipments($equipmentQuote)?`$select=_xrmt_homelocationid_value")._xrmt_homelocationid_value
        if ($null -eq $value) { '<null>' } else { $value }
    }
    $equipmentBulkRetired = Id xrmt_equipment 'EQ-SPIKE-BULKRET'
    Track xrmt_equipments $equipmentBulkRetired
    Check 'UpsertMultiple create with inactive state fails the whole chunk' 'ERROR:*0x80048408*|not created' {
        $row = Equipment 'EQ-SPIKE-BULKRET' @{ statecode = 1; statuscode = 2 }
        $row.Insert(0, 'xrmt_equipmentid', "$equipmentBulkRetired")
        $observed = try {
            $null = Invoke-DataverseUpsertMultiple -TableSetName xrmt_equipments -TableLogicalName xrmt_equipment -Rows @($row) -Connection $target.Connection -ErrorAction Stop
            'accepted'
        }
        catch { $message = $_.Exception.Message -replace '\s+', ' '; 'ERROR: ' + $message.Substring(0, [Math]::Min(200, $message.Length)) }
        $exists = @((Api "xrmt_equipments?`$select=xrmt_equipmentid&`$filter=xrmt_equipmentid eq $equipmentBulkRetired").value).Count
        "$observed|$(if ($exists) { 'created' } else { 'not created' })"
    }
    Check 'UpsertMultiple update of an inactive row (state omitted) keeps the state' '1/2' {
        Api "xrmt_equipments($equipmentRetired)" PATCH ([ordered]@{ statecode = 1; statuscode = 2 }) | Out-Null
        $null = Invoke-DataverseUpsertMultiple -TableSetName xrmt_equipments -TableLogicalName xrmt_equipment -Connection $target.Connection -Rows @(
            [ordered]@{ xrmt_equipmentid = "$equipmentRetired"; xrmt_serialnumber = 'SPIKE-SN-2' })
        $row = Api "xrmt_equipments($equipmentRetired)?`$select=statecode,statuscode,xrmt_serialnumber"; "$($row.statecode)/$($row.statuscode)"
    }

    # --- Cascades -----------------------------------------------------------------------------------------------------
    Check 'Restrict: deleting equipment that has rental lines fails' 'ERROR:*' { Api "xrmt_equipments($equipment)" DELETE | Out-Null; 'deleted' }
    Check 'Restrict: deleting a location used as pickup fails' 'ERROR:*' { Api "xrmt_locations($location)" DELETE | Out-Null; 'deleted' }
    Check 'Parental: deleting a rental deletes its lines' '0' {
        Api "xrmt_rentals($rentalEu)" DELETE | Out-Null
        @((Api "xrmt_rentallines?`$select=xrmt_rentallineid&`$filter=xrmt_rentallineid eq $(Id xrmt_rentalline 'R-SPIKE-EU/1')").value).Count
    }
}
finally {
    Write-Host 'Cleanup'
    try { Api "xrmt_equipments($equipment)/xrmt_equipment_tag(`$ref)?`$id=$($target.Url)api/data/v9.2/xrmt_tags($tag)" DELETE | Out-Null } catch { }
    $order = 'xrmt_rentallines', 'xrmt_rentals', 'xrmt_equipments', 'contacts', 'accounts', 'xrmt_tags', 'xrmt_locations', 'xrmt_equipmentcategories'
    $remaining = 0
    foreach ($set in $order) {
        $ids = @($rows | Where-Object EntitySet -EQ $set | ForEach-Object { $_.Id } | Select-Object -Unique)
        [array]::Reverse($ids)
        foreach ($id in $ids) {
            try { Api "$set($id)" DELETE | Out-Null }
            catch { if ($_.Exception.Message -notmatch 'Does Not Exist|0x80040217|not exist') { Write-Warning "Could not delete $set($id): $($_.Exception.Message)" } }
        }
        foreach ($id in $ids) {
            $primary = if ($set -eq 'xrmt_equipmentcategories') { 'xrmt_equipmentcategoryid' } elseif ($set -eq 'accounts') { 'accountid' } elseif ($set -eq 'contacts') { 'contactid' } else { $set.TrimEnd('s') + 'id' }
            $remaining += @((Api "$($set)?`$select=$primary&`$filter=$primary eq $id").value).Count
        }
    }
    $results.Add([pscustomobject]@{ Check = 'Cleanup leaves no spike rows'; Expected = '0'; Observed = "$remaining"; Match = $remaining -eq 0; Ms = 0 })
    Write-Host "  remaining spike rows: $remaining"
}

if ($ResultPath) { $results | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $ResultPath -Encoding utf8NoBOM }
$results

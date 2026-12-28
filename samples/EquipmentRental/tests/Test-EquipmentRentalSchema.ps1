#Requires -Version 7.5
<#
.SYNOPSIS
    Read-only verification that the Equipment Rental schema in a Dataverse environment matches the offline data
    generator and the approved design.

.DESCRIPTION
    Performs GET requests only. The expectations come from two places:
      - The generator (EquipmentRental.Data.psm1): entity sets, column types, maximum lengths, decimal precision,
        choice values and labels, and status reasons. Every column the generator writes must exist and be writable.
      - The design, for metadata the generator does not depend on: ownership, date behaviors, calculated columns,
        relationship cascades and alternate keys (which must be Active).

    Exits with code 1 when any check differs. With -ResultPath the results are also written as JSON.
#>
[CmdletBinding()]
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
$data = Import-Module (Join-Path $scripts 'EquipmentRental.Data.psm1') -Force -PassThru

$parameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
if ($PSBoundParameters.ContainsKey('OrganizationId')) { $parameters.OrganizationId = $OrganizationId }
$target = Connect-EquipmentRentalTarget @parameters
[void](Assert-EquipmentRentalPublisher $target)

# The generator's schema is the single source of truth for everything it writes.
$generatorTables, $choices, $statuses = & $data { $script:Tables, $script:Choices, $script:Statuses }

$design = @{
    Ownership    = @{
        xrmt_equipmentcategory = 'OrganizationOwned'; xrmt_location = 'OrganizationOwned'; xrmt_tag = 'OrganizationOwned'
        xrmt_equipment = 'UserOwned'; xrmt_rental = 'UserOwned'; xrmt_rentalline = 'UserOwned'
    }
    DateBehavior = @{
        'xrmt_equipment.xrmt_purchasedate' = 'DateOnly/DateOnly'
        'xrmt_equipment.xrmt_nextserviceon' = 'TimeZoneIndependent/DateAndTime'
        'xrmt_rental.xrmt_pickupon' = 'UserLocal/DateAndTime'
        'xrmt_rental.xrmt_dueon' = 'UserLocal/DateAndTime'
        'xrmt_rental.xrmt_returnedon' = 'UserLocal/DateAndTime'
    }
    Calculated   = @{ 'xrmt_rentalline.xrmt_days' = 'Integer'; 'xrmt_rentalline.xrmt_linetotal' = 'Money' }
    # Relationship -> referenced/referencing/lookup/delete cascade.
    OneToMany    = [ordered]@{
        xrmt_equipmentcategory_parent    = 'xrmt_equipmentcategory/xrmt_equipmentcategory/xrmt_parentcategoryid/RemoveLink'
        xrmt_equipmentcategory_equipment = 'xrmt_equipmentcategory/xrmt_equipment/xrmt_categoryid/Restrict'
        xrmt_location_equipment_home     = 'xrmt_location/xrmt_equipment/xrmt_homelocationid/RemoveLink'
        xrmt_contact_rental_sitecontact  = 'contact/xrmt_rental/xrmt_sitecontactid/RemoveLink'
        xrmt_location_rental_pickup      = 'xrmt_location/xrmt_rental/xrmt_pickuplocationid/Restrict'
        xrmt_location_rental_return      = 'xrmt_location/xrmt_rental/xrmt_returnlocationid/RemoveLink'
        xrmt_rental_rentalline           = 'xrmt_rental/xrmt_rentalline/xrmt_rentalid/Cascade'
        xrmt_equipment_rentalline        = 'xrmt_equipment/xrmt_rentalline/xrmt_equipmentid/Restrict'
        xrmt_account_rental_customer     = 'account/xrmt_rental/xrmt_customerid/Restrict'
        xrmt_contact_rental_customer     = 'contact/xrmt_rental/xrmt_customerid/Restrict'
    }
    Hierarchical = 'xrmt_equipmentcategory_parent'
    Keys         = [ordered]@{
        xrmt_equipmentcategory = 'xrmt_code_key=xrmt_code'
        xrmt_location          = 'xrmt_code_key=xrmt_code'
        xrmt_tag               = 'xrmt_name_key=xrmt_name'
        xrmt_equipment         = 'xrmt_assettag_key=xrmt_assettag'
        xrmt_rental            = 'xrmt_rentalnumber_key=xrmt_rentalnumber'
        xrmt_rentalline        = 'xrmt_rental_line_key=xrmt_rentalid+xrmt_linenumber'
    }
}

$results = [Collections.Generic.List[object]]::new()
$requests = 0
function Get-Metadata([string] $Uri) { $script:requests++; Invoke-ErWebApi $target $Uri }
function Compare-Value([string] $Name, [object] $Expected, [object] $Observed) {
    $result = [pscustomobject]@{ Check = $Name; Expected = [string]$Expected; Observed = [string]$Observed; Match = [string]$Expected -ceq [string]$Observed }
    $results.Add($result)
    if (-not $result.Match) { Write-Host "  [DIFF] $Name expected '$($result.Expected)' observed '$($result.Observed)'" }
}
function Get-Label([object] $Label) { if ($Label -and $Label.UserLocalizedLabel) { $Label.UserLocalizedLabel.Label } }
function Format-Options([object[]] $Options) {
    (@($Options | Sort-Object Value | ForEach-Object { "$($_.Value)=$(Get-Label $_.Label)" }) -join ', ')
}
function Format-Expected([Collections.IDictionary] $Map) {
    (@($Map.GetEnumerator() | Sort-Object Value | ForEach-Object { "$($_.Value)=$($_.Key)" }) -join ', ')
}
function ConvertTo-Map([object[]] $Items, [string] $Key = 'LogicalName') {
    $map = @{}
    foreach ($item in $Items) { $map[$item.$Key] = $item }
    $map
}

$watch = [Diagnostics.Stopwatch]::StartNew()
Write-Host "Verifying Equipment Rental metadata in $($target.FriendlyName) ($($target.Url))"

$solution = Get-EquipmentRentalSolution $target
Compare-Value 'solution EquipmentRental installed (unmanaged)' 'False' $(if ($solution) { $solution.ismanaged } else { 'missing' })

$expectedTypes = @{
    id = 'Uniqueidentifier'; text = 'String|Memo'; lookup = 'Lookup'; customer = 'Customer'; choice = 'Picklist'
    multichoice = 'MultiSelectPicklistType'; date = 'DateTime'; datetime = 'DateTime'; int = 'Integer'; decimal = 'Decimal'
    money = 'Money'; bool = 'Boolean'
}
$systemTypes = @{ statecode = 'State'; statuscode = 'Status' }
$columnCount = 0

foreach ($table in $generatorTables.Values) {
    if (-not $table.Id) { continue }   # The N:N intersect table is checked with the relationships.
    $name = $table.Name
    $base = "EntityDefinitions(LogicalName='$name')"
    $entity = Get-Metadata "$base`?`$select=EntitySetName,OwnershipType"
    Compare-Value "$name entity set" $table.EntitySet $entity.EntitySetName
    if ($design.Ownership.ContainsKey($name)) { Compare-Value "$name ownership" $design.Ownership[$name] $entity.OwnershipType }

    $attributes = ConvertTo-Map (Get-Metadata "$base/Attributes?`$select=LogicalName,AttributeType,AttributeTypeName,SourceType,IsValidForCreate,IsValidForUpdate,RequiredLevel").value
    $strings = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.StringAttributeMetadata?`$select=LogicalName,MaxLength").value
    $memos = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.MemoAttributeMetadata?`$select=LogicalName,MaxLength").value
    $decimals = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.DecimalAttributeMetadata?`$select=LogicalName,Precision").value
    $dates = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.DateTimeAttributeMetadata?`$select=LogicalName,Format,DateTimeBehavior").value
    $lookups = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.LookupAttributeMetadata?`$select=LogicalName,Targets").value
    $picklists = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.PicklistAttributeMetadata?`$select=LogicalName&`$expand=OptionSet(`$select=Options),GlobalOptionSet(`$select=Name,Options)").value
    $multi = ConvertTo-Map (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.MultiSelectPicklistAttributeMetadata?`$select=LogicalName&`$expand=OptionSet(`$select=Options)").value

    foreach ($column in $table.Columns) {
        $columnCount++
        $label = "$name.$($column.Name)"
        $attribute = $attributes[$column.Name]
        if (-not $attribute) { Compare-Value "$label exists" 'present' 'missing'; continue }
        $observedType = if ($attribute.AttributeType -eq 'Virtual') { $attribute.AttributeTypeName.Value } else { $attribute.AttributeType }
        $expectedType = if ($systemTypes.ContainsKey($column.Name)) { $systemTypes[$column.Name] } else { $expectedTypes[$column.Type] }
        Compare-Value "$label type" $expectedType $(if ($observedType -match "^($expectedType)$") { $expectedType } else { $observedType })
        # Every column the generator writes must be a simple, writable column (statecode is writable by update only).
        $writable = ($attribute.IsValidForCreate -or $attribute.IsValidForUpdate) -and [int]$attribute.SourceType -eq 0
        Compare-Value "$label writable" 'True' $writable
        # Custom columns of custom tables are required exactly when the generator always supplies them.
        if ($name -like 'xrmt_*' -and $column.Name -like 'xrmt_*' -and $column.Type -ne 'id') {
            Compare-Value "$label required level" $(if ($column.Required) { 'ApplicationRequired' } else { 'None' }) $attribute.RequiredLevel.Value
        }

        switch ($column.Type) {
            'text' {
                $text = if ($strings[$column.Name]) { $strings[$column.Name] } else { $memos[$column.Name] }
                Compare-Value "$label max length" $column.Max $text.MaxLength
            }
            'decimal' { Compare-Value "$label precision" ($column.Format.Length - 2) $decimals[$column.Name].Precision }
            'date' { Compare-Value "$label format" 'DateOnly' $dates[$column.Name].Format }
            { $_ -in 'lookup', 'customer' } {
                $expectedTargets = if ($column.Targets) { $column.Targets } else { @($column.Target) }
                Compare-Value "$label targets" ((@($expectedTargets) | Sort-Object) -join ',') ((@($lookups[$column.Name].Targets) | Sort-Object) -join ',')
            }
            'choice' {
                $picklist = $picklists[$column.Name]
                $options = if ($picklist.GlobalOptionSet) { $picklist.GlobalOptionSet.Options } else { $picklist.OptionSet.Options }
                Compare-Value "$label options" (Format-Expected $choices[$column.Choice]) (Format-Options $options)
            }
            'multichoice' { Compare-Value "$label options" (Format-Expected $choices[$column.Choice]) (Format-Options $multi[$column.Name].OptionSet.Options) }
        }
    }

    foreach ($entry in $design.DateBehavior.GetEnumerator() | Where-Object { $_.Key -like "$name.*" }) {
        $date = $dates[$entry.Key.Split('.')[1]]
        Compare-Value "$($entry.Key) behavior" $entry.Value "$($date.DateTimeBehavior.Value)/$($date.Format)"
    }
    foreach ($entry in $design.Calculated.GetEnumerator() | Where-Object { $_.Key -like "$name.*" }) {
        $attribute = $attributes[$entry.Key.Split('.')[1]]
        Compare-Value "$($entry.Key) calculated" "$($entry.Value)/1" $(if ($attribute) { "$($attribute.AttributeType)/$($attribute.SourceType)" } else { 'missing' })
    }

    if ($table.Status -ne 'Default') {
        $status = (Get-Metadata "$base/Attributes/Microsoft.Dynamics.CRM.StatusAttributeMetadata?`$select=LogicalName&`$expand=OptionSet(`$select=Options)").value[0]
        $expected = (@($statuses[$table.Status].GetEnumerator() | Sort-Object { $_.Value[1] } | ForEach-Object { "$($_.Value[1])=$($_.Key)@$($_.Value[0])" }) -join ', ')
        $observed = (@($status.OptionSet.Options | Sort-Object Value | ForEach-Object { "$($_.Value)=$(Get-Label $_.Label)@$($_.State)" }) -join ', ')
        Compare-Value "$name status reasons" $expected $observed
    }

    if ($design.Keys.Contains($name)) {
        $keys = @((Get-Metadata "$base/Keys?`$select=SchemaName,KeyAttributes,EntityKeyIndexStatus").value)
        $observedKeys = (@($keys | Sort-Object SchemaName | ForEach-Object { "$($_.SchemaName.ToLowerInvariant())=$($_.KeyAttributes -join '+')" }) -join '; ')
        Compare-Value "$name alternate keys" $design.Keys[$name] $observedKeys
        foreach ($key in $keys) { Compare-Value "$name.$($key.SchemaName) index" 'Active' $key.EntityKeyIndexStatus }
    }
}

foreach ($entry in $design.OneToMany.GetEnumerator()) {
    $relationship = @((Get-Metadata "RelationshipDefinitions/Microsoft.Dynamics.CRM.OneToManyRelationshipMetadata?`$select=SchemaName,ReferencedEntity,ReferencingEntity,ReferencingAttribute,CascadeConfiguration,IsHierarchical&`$filter=SchemaName eq '$($entry.Key)'").value)
    $observed = if ($relationship.Count -eq 1) {
        $r = $relationship[0]
        "$($r.ReferencedEntity)/$($r.ReferencingEntity)/$($r.ReferencingAttribute)/$($r.CascadeConfiguration.Delete)"
    } else { "found $($relationship.Count)" }
    Compare-Value "relationship $($entry.Key)" $entry.Value $observed
    if ($relationship.Count -eq 1) { Compare-Value "relationship $($entry.Key) hierarchical" ($entry.Key -eq $design.Hierarchical) $relationship[0].IsHierarchical }
}
$intersect = $generatorTables['xrmt_equipment_tag']
$manyToMany = @((Get-Metadata "RelationshipDefinitions/Microsoft.Dynamics.CRM.ManyToManyRelationshipMetadata?`$select=SchemaName,IntersectEntityName,Entity1LogicalName,Entity1IntersectAttribute,Entity2LogicalName,Entity2IntersectAttribute&`$filter=SchemaName eq '$($intersect.Name)'").value)
$observedManyToMany = if ($manyToMany.Count -eq 1) {
    $m = $manyToMany[0]; "$($m.IntersectEntityName): $($m.Entity1LogicalName).$($m.Entity1IntersectAttribute), $($m.Entity2LogicalName).$($m.Entity2IntersectAttribute)"
} else { "found $($manyToMany.Count)" }
$expectedManyToMany = "$($intersect.EntitySet): " + ((@($intersect.Columns) | ForEach-Object { "$($_.Target).$($_.Name)" }) -join ', ')
Compare-Value "relationship $($intersect.Name)" $expectedManyToMany $observedManyToMany

# Fixture stamp definition (milestone 4A): JSON environment variable in the EquipmentRental solution. Its value is
# environment data written by provisioning and is not part of the solution.
$stampDefinition = @((Get-Metadata "environmentvariabledefinitions?`$select=environmentvariabledefinitionid,schemaname,type&`$filter=schemaname eq 'xrmt_FixtureStamp'").value)
Compare-Value 'environment variable xrmt_FixtureStamp type' '100000003' $(if ($stampDefinition.Count -eq 1) { $stampDefinition[0].type } else { "found $($stampDefinition.Count)" })
if ($stampDefinition.Count -eq 1 -and $solution) {
    $inSolution = @((Get-Metadata "solutioncomponents?`$select=solutioncomponentid&`$filter=_solutionid_value eq $($solution.solutionid) and objectid eq $($stampDefinition[0].environmentvariabledefinitionid)").value).Count
    Compare-Value 'environment variable xrmt_FixtureStamp in solution EquipmentRental' '1' $inSolution
}

$differences = @($results | Where-Object { -not $_.Match })
Write-Host ("{0} checks ({1} generator columns), {2} differences, {3} metadata requests in {4:N1} s" -f `
        $results.Count, $columnCount, $differences.Count, $requests, $watch.Elapsed.TotalSeconds)
if ($ResultPath) { $results | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $ResultPath -Encoding utf8NoBOM }
if ($differences.Count) { exit 1 }

#Requires -Version 7.5
<#
    Provisioning engine for the Equipment Rental fixture datasets: table model, live scan with ownership
    classification, plan, PSDataverse write stages, foreign-reference protection, verification and the fixture stamp.

    Publish-, Test- and Remove-EquipmentRentalData.ps1 orchestrate these functions. Everything that does not talk to
    Dataverse (model, payloads, plans, stage order, failure classification, manifest comparison) is pure and covered
    offline by tests/EquipmentRental.Provisioning.Tests.ps1.

    PSDataverse owns the transport: chunking, $batch envelopes, concurrency, DOP hints and throttling. This module only
    decides what to write, in which order, and through which PSDataverse command, as configured per table and
    operation. There is deliberately no write retry: every write is an idempotent upsert, a diffed association or a
    fixture-owned delete, so the recovery for a failed or interrupted run is to re-read the target and run again.
#>

Set-StrictMode -Version 3.0

$script:DataModule = Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Data.psm1') -PassThru
Import-Module (Join-Path $PSScriptRoot 'EquipmentRental.Target.psm1')
$script:Invariant = [Globalization.CultureInfo]::InvariantCulture
$script:SystemColumns = @('statecode', 'statuscode', 'overriddencreatedon')
$script:UpsertOrder = @('xrmt_equipmentcategory', 'xrmt_location', 'xrmt_tag', 'account', 'contact', 'xrmt_equipment', 'xrmt_rental', 'xrmt_rentalline')
$script:RemoveOrder = @('xrmt_rentalline', 'xrmt_rental', 'xrmt_equipment', 'contact', 'account', 'xrmt_tag', 'xrmt_location', 'xrmt_equipmentcategory')
# Lookups written after both ends exist: account.primarycontactid closes the account <-> contact cycle.
$script:DeferredLookups = @{ account = @('primarycontactid') }
# Standard tables hold other data; only rows with fixture key shapes (or at fixture IDs) are candidates.
$script:CandidateFilters = @{
    account = "startswith(accountnumber,'ER-A')"
    contact = "endswith(emailaddress1,'@equipmentrental.example')"
}
$script:CalculatedColumns = @{ xrmt_rentalline = @('xrmt_days', 'xrmt_linetotal') }
$script:LookupAnnotation = '@Microsoft.Dynamics.CRM.lookuplogicalname'
$script:ScanPreference = 'odata.include-annotations="Microsoft.Dynamics.CRM.lookuplogicalname",odata.maxpagesize=5000'
$script:StampSchemaName = 'xrmt_FixtureStamp'
$script:StampFormat = 1

# "<table>.<lookup>.<target>" -> navigation property. Resolved from live metadata by Resolve-EquipmentRentalNavigation;
# these defaults (verified in the sandbox) serve offline planning and tests.
$script:DefaultNavigation = @{
    'xrmt_equipmentcategory.xrmt_parentcategoryid.xrmt_equipmentcategory' = 'xrmt_ParentCategoryId'
    'account.primarycontactid.contact'                                    = 'primarycontactid'
    'contact.parentcustomerid.account'                                    = 'parentcustomerid_account'
    'contact.parentcustomerid.contact'                                    = 'parentcustomerid_contact'
    'xrmt_equipment.xrmt_categoryid.xrmt_equipmentcategory'               = 'xrmt_CategoryId'
    'xrmt_equipment.xrmt_homelocationid.xrmt_location'                    = 'xrmt_HomeLocationId'
    'xrmt_rental.xrmt_customerid.account'                                 = 'xrmt_CustomerId_account'
    'xrmt_rental.xrmt_customerid.contact'                                 = 'xrmt_CustomerId_contact'
    'xrmt_rental.xrmt_sitecontactid.contact'                              = 'xrmt_SiteContactId'
    'xrmt_rental.xrmt_pickuplocationid.xrmt_location'                     = 'xrmt_PickupLocationId'
    'xrmt_rental.xrmt_returnlocationid.xrmt_location'                     = 'xrmt_ReturnLocationId'
    'xrmt_rentalline.xrmt_rentalid.xrmt_rental'                           = 'xrmt_RentalId'
    'xrmt_rentalline.xrmt_equipmentid.xrmt_equipment'                     = 'xrmt_EquipmentId'
}

#region Settings

# Operation -> transports it may use. *Multiple transports are PSDataverse's streaming bulk commands; Batch sends
# $batch change sets through Invoke-DataverseRequest -BatchSize; Request sends individual requests.
$script:Operations = [ordered]@{
    Upsert       = @('UpsertMultiple', 'Batch', 'Request')
    Update       = @('UpdateMultiple', 'Batch', 'Request')
    ClearLookup  = @('Batch', 'Request')
    Associate    = @('Batch', 'Request')
    Disassociate = @('Batch', 'Request')
    Delete       = @('Batch', 'Request')
    Read         = @('Request')
}
# Deletes and disassociations default to individual requests: inside a change set, one row that is already gone
# would roll back the whole set, while individually a 404 simply counts as done. For Read, ChunkSize is the number
# of IDs per foreign-reference query.
$script:DefaultSettings = @{
    Upsert       = @{ Transport = 'UpsertMultiple'; ChunkSize = 100; MaxDop = 4 }
    Update       = @{ Transport = 'Batch'; ChunkSize = 50; MaxDop = 4 }
    ClearLookup  = @{ Transport = 'Batch'; ChunkSize = 50; MaxDop = 4 }
    Associate    = @{ Transport = 'Batch'; ChunkSize = 50; MaxDop = 4 }
    Disassociate = @{ Transport = 'Request'; ChunkSize = 1; MaxDop = 4 }
    Delete       = @{ Transport = 'Request'; ChunkSize = 1; MaxDop = 4 }
    Read         = @{ Transport = 'Request'; ChunkSize = 50; MaxDop = 8 }
}
$script:SettingTables = @($script:UpsertOrder) + 'xrmt_equipment_tag'

function script:Merge-ErSetting([hashtable] $Base, [Collections.IDictionary] $Override, [string] $Context) {
    $merged = $Base.Clone()
    foreach ($name in $Override.Keys) {
        if ($name -notin 'Transport', 'ChunkSize', 'MaxDop') { throw "$Context has unknown setting '$name'. Use Transport, ChunkSize and MaxDop." }
        $merged[$name] = $Override[$name]
    }
    $merged
}

function script:Assert-ErSetting([string] $Operation, [hashtable] $Setting, [string] $Context) {
    $transport = [string]$Setting.Transport
    if ($transport -notin $script:Operations[$Operation]) {
        throw "$Context uses transport '$transport'; $Operation supports $($script:Operations[$Operation] -join ', ')."
    }
    $chunk = $Setting.ChunkSize -as [int]
    $dop = $Setting.MaxDop -as [int]
    if ($null -eq $chunk -or $chunk -lt 1 -or $chunk -gt 1000) { throw "$Context ChunkSize must be between 1 and 1000." }
    if ($null -eq $dop -or $dop -lt 1 -or $dop -gt 64) { throw "$Context MaxDop must be between 1 and 64." }
    [pscustomobject]@{ Operation = $Operation; Transport = $transport; ChunkSize = $chunk; MaxDop = $dop }
}

function Get-EquipmentRentalProvisioningSettings {
    <#
    .SYNOPSIS
        Resolves transport, chunk size and concurrency for every table and operation.
    .DESCRIPTION
        Settings come from a JSON file (-Path) or a dictionary (-Settings) with two optional sections:

            { "defaults": { "Upsert": { "ChunkSize": 200 } },
              "tables":   { "xrmt_rentalline": { "Upsert": { "Transport": "Batch", "ChunkSize": 50, "MaxDop": 2 } } } }

        Precedence: built-in defaults, then "defaults", then "tables". Unknown sections, tables, operations,
        settings and transports are rejected.
    #>
    [CmdletBinding()]
    param([string] $Path, [Collections.IDictionary] $Settings)

    if ($Path -and $Settings) { throw 'Use either -Path or -Settings, not both.' }
    if ($Path) { $Settings = Get-Content -Raw -LiteralPath $Path | ConvertFrom-Json -AsHashtable }
    $defaults = @{}
    foreach ($operation in $script:Operations.Keys) { $defaults[$operation] = $script:DefaultSettings[$operation].Clone() }
    $tableOverrides = @{}
    if ($Settings) {
        foreach ($section in $Settings.Keys) {
            if ($section -eq 'defaults') {
                foreach ($operation in $Settings[$section].Keys) {
                    if (-not $script:Operations.Contains($operation)) { throw "Unknown operation '$operation' in defaults. Use $($script:Operations.Keys -join ', ')." }
                    $defaults[$operation] = Merge-ErSetting $defaults[$operation] $Settings[$section][$operation] "defaults.$operation"
                }
            }
            elseif ($section -eq 'tables') {
                foreach ($table in $Settings[$section].Keys) {
                    if ($table -notin $script:SettingTables) { throw "Unknown table '$table' in settings. Use $($script:SettingTables -join ', ')." }
                    $tableOverrides[$table] = $Settings[$section][$table]
                }
            }
            else { throw "Unknown settings section '$section'. Use 'defaults' and 'tables'." }
        }
    }
    $resolvedDefaults = [ordered]@{}
    foreach ($operation in $script:Operations.Keys) { $resolvedDefaults[$operation] = Assert-ErSetting $operation $defaults[$operation] "defaults.$operation" }
    $tables = [ordered]@{}
    foreach ($table in $script:SettingTables) {
        $resolved = [ordered]@{}
        foreach ($operation in $script:Operations.Keys) {
            $setting = $defaults[$operation]
            if ($tableOverrides.ContainsKey($table) -and $tableOverrides[$table].Contains($operation)) {
                $setting = Merge-ErSetting $setting $tableOverrides[$table][$operation] "tables.$table.$operation"
            }
            $resolved[$operation] = Assert-ErSetting $operation $setting "tables.$table.$operation"
        }
        if ($tableOverrides.ContainsKey($table)) {
            foreach ($operation in $tableOverrides[$table].Keys) {
                if (-not $script:Operations.Contains($operation)) { throw "Unknown operation '$operation' in tables.$table. Use $($script:Operations.Keys -join ', ')." }
            }
        }
        $tables[$table] = $resolved
    }
    [pscustomobject]@{ Defaults = $resolvedDefaults; Tables = $tables }
}

function Get-EquipmentRentalStageSetting {
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Settings, [string] $Table, [Parameter(Mandatory)][string] $Operation)
    if ($Table -and $Settings.Tables.Contains($Table)) { return $Settings.Tables[$Table][$Operation] }
    $Settings.Defaults[$Operation]
}

function Get-EquipmentRentalRequiredCapability {
    <#
    .SYNOPSIS
        Lists the PSDataverse capabilities the resolved settings need (see Get-EquipmentRentalPSDataverseCapability).
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Settings)
    $required = [Collections.Generic.SortedSet[string]]::new([string[]]@('Connect.Named', 'Request.Pipeline'))
    foreach ($table in $Settings.Tables.Values) {
        foreach ($setting in $table.Values) {
            if ($setting.Transport -like '*Multiple') { [void]$required.Add("Bulk.$($setting.Transport)"); [void]$required.Add('Bulk.Support') }
        }
    }
    @($required)
}

#endregion

#region Model

function Resolve-EquipmentRentalNavigation {
    <#
    .SYNOPSIS
        Reads lookup navigation property names from live metadata ("<table>.<lookup>.<target>" -> name).
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Target)
    $map = @{}
    foreach ($table in $script:UpsertOrder) {
        $relationships = (Invoke-ErWebApi $Target "EntityDefinitions(LogicalName='$table')/ManyToOneRelationships?`$select=ReferencingAttribute,ReferencedEntity,ReferencingEntityNavigationPropertyName").value
        foreach ($relationship in $relationships) {
            $map["$table.$($relationship.ReferencingAttribute).$($relationship.ReferencedEntity)"] = $relationship.ReferencingEntityNavigationPropertyName
        }
    }
    $map
}

function Get-EquipmentRentalProvisioningModel {
    <#
    .SYNOPSIS
        Builds the provisioning view of the generator's tables: written columns, lookups with navigation properties,
        deferred and self-referencing lookups, candidate filters and the N:N intersect.
    #>
    [CmdletBinding()]
    param(
        [hashtable] $Navigation = $script:DefaultNavigation,
        [string] $IntersectEntitySet = 'xrmt_equipment_tagset'
    )

    $generator = & $script:DataModule { $script:Tables }
    $statuses = & $script:DataModule { $script:Statuses }
    $entitySets = @{}
    foreach ($table in $generator.Values) { $entitySets[$table.Name] = $table.EntitySet }
    $tables = [ordered]@{}
    foreach ($name in $script:UpsertOrder) {
        $source = $generator[$name]
        $data = [Collections.Generic.List[object]]::new()
        $lookups = [Collections.Generic.List[object]]::new()
        foreach ($column in $source.Columns) {
            if ($column.Type -eq 'id' -or $column.Name -in $script:SystemColumns) { continue }
            if ($column.Type -notin 'lookup', 'customer') { $data.Add($column); continue }
            $targets = if ($column.Targets) { @($column.Targets) } else { @($column.Target) }
            $properties = @{}
            foreach ($targetTable in $targets) {
                $key = "$name.$($column.Name).$targetTable"
                if (-not $Navigation.ContainsKey($key)) { throw "No navigation property is known for lookup $key." }
                $properties[$targetTable] = $Navigation[$key]
            }
            $lookups.Add([pscustomobject]@{
                    Name       = $column.Name
                    Property   = $column.Property
                    Targets    = [string[]]@($targets)
                    Navigation = $properties
                    Deferred   = $null -ne $script:DeferredLookups[$name] -and $column.Name -in $script:DeferredLookups[$name]
                    Self       = $targets -contains $name
                })
        }
        $statusLabels = @{}
        foreach ($entry in $statuses[$source.Status].GetEnumerator()) { $statusLabels["$($entry.Value[0])/$($entry.Value[1])"] = $entry.Key }
        $tables[$name] = [pscustomobject]@{
            Name         = $name
            EntitySet    = $source.EntitySet
            Id           = $source.Id
            Key          = $source.Key
            File         = $source.File
            Data         = $data.ToArray()
            Lookups      = $lookups.ToArray()
            Filter       = $script:CandidateFilters[$name]
            Calculated   = @($script:CalculatedColumns[$name] | Where-Object { $_ })
            StatusLabels = $statusLabels
            HasSelf      = [bool]($lookups | Where-Object Self)
        }
    }
    [pscustomobject]@{
        Tables     = $tables
        EntitySets = $entitySets
        Intersect  = [pscustomobject]@{
            Name = 'xrmt_equipment_tag'; EntitySet = $IntersectEntitySet; File = 'xrmt_equipment_tag.ndjson'; Navigation = 'xrmt_equipment_tag'
            Entity1 = 'xrmt_equipment'; Attribute1 = 'xrmt_equipmentid'; Entity2 = 'xrmt_tag'; Attribute2 = 'xrmt_tagid'
        }
    }
}

#endregion

#region Rows

function script:ConvertFrom-ErJsonElement([Text.Json.JsonElement] $Element) {
    $kind = $Element.ValueKind
    if ($kind -eq [Text.Json.JsonValueKind]::String) { return $Element.GetString() }
    # Integral numbers stay integers: serializers write a whole [decimal] as 128810000.0, which Dataverse rejects for
    # Int32 and choice columns. Fractions keep their exact decimal text; doubles would add rounding noise to sums.
    if ($kind -eq [Text.Json.JsonValueKind]::Number) {
        [int] $int = 0; [long] $long = 0
        if ($Element.TryGetInt32([ref] $int)) { return $int }
        if ($Element.TryGetInt64([ref] $long)) { return $long }
        return [decimal]::Parse($Element.GetRawText(), [Globalization.NumberStyles]::Float, $script:Invariant)
    }
    if ($kind -eq [Text.Json.JsonValueKind]::True) { return $true }
    if ($kind -eq [Text.Json.JsonValueKind]::False) { return $false }
    if ($kind -eq [Text.Json.JsonValueKind]::Object) {
        $object = [ordered]@{}
        foreach ($property in $Element.EnumerateObject()) { $object[$property.Name] = ConvertFrom-ErJsonElement $property.Value }
        return $object
    }
    if ($kind -eq [Text.Json.JsonValueKind]::Array) { return , @(foreach ($item in $Element.EnumerateArray()) { ConvertFrom-ErJsonElement $item }) }
    $null
}

function ConvertFrom-EquipmentRentalJson {
    <#
    .SYNOPSIS
        Parses JSON into ordered dictionaries with integral numbers as [int]/[long] and fractions as exact [decimal].
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory, ValueFromPipeline)][string] $Json)
    process {
        $document = [Text.Json.JsonDocument]::Parse($Json)
        try { ConvertFrom-ErJsonElement $document.RootElement } finally { $document.Dispose() }
    }
}

function script:Read-ErNdjson([string] $Path) {
    foreach ($line in [IO.File]::ReadLines($Path)) {
        if ([string]::IsNullOrWhiteSpace($line)) { continue }
        $document = [Text.Json.JsonDocument]::Parse($line)
        try { ConvertFrom-ErJsonElement $document.RootElement } finally { $document.Dispose() }
    }
}

function script:Format-ErCanonical([object] $Value, [string] $Type) {
    if ($null -eq $Value) { return "`0" }
    if ($Type -eq 'multichoice') {
        return ((@(([string]$Value) -split ',' | Where-Object { $_ } | ForEach-Object { [long]$_ }) | Sort-Object) -join ',')
    }
    # Dataverse returns money as 120.0000 and decimals at column precision; 120.00 and 120.0000 are equal.
    if ($Value -is [decimal]) { return $Value.ToString('0.############################', $script:Invariant) }
    if ($Value -is [bool]) { return $(if ($Value) { 'true' } else { 'false' }) }
    [string]$Value
}

function ConvertTo-EquipmentRentalRowState {
    <#
    .SYNOPSIS
        Reduces a row in Web API read shape (generated NDJSON or a live response) to what provisioning compares.
    .DESCRIPTION
        Hash covers the written non-lookup columns, canonicalized so that equal values from the generator and from
        Dataverse compare equal. Lookups are kept as "<table>:<id>" so clears and polymorphic targets are exact.
        Memory per row is an ID, a hash, a few lookups and the state, independent of the text it carries.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Collections.IDictionary] $Row,
        [Parameter(Mandatory)] $Table,
        [ValidateSet('Desired', 'Live')][string] $Source = 'Desired'
    )

    $id = ([string]$Row[$Table.Id]).ToLowerInvariant()
    $text = [Text.StringBuilder]::new()
    foreach ($column in $Table.Data) {
        [void]$text.Append($column.Name).Append([char]0x1E).Append((Format-ErCanonical $Row[$column.Name] $column.Type).Replace([string][char]0x1F, '\u001f')).Append([char]0x1F)
    }
    $hash = [Convert]::ToBase64String([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($text.ToString())))
    $lookups = @{}
    $parent = $null
    foreach ($lookup in $Table.Lookups) {
        $value = $Row[$lookup.Property]
        if ($null -eq $value -or "$value" -eq '') { $lookups[$lookup.Name] = $null; continue }
        $entity = $Row["$($lookup.Property)$script:LookupAnnotation"]
        if (-not $entity) {
            if ($lookup.Targets.Count -ne 1) { throw "$($Table.Name) $($id): polymorphic lookup $($lookup.Name) has no $script:LookupAnnotation annotation." }
            $entity = $lookup.Targets[0]
        }
        if ($entity -notin $lookup.Targets) { throw "$($Table.Name) $($id): lookup $($lookup.Name) refers to unexpected table '$entity'." }
        $reference = ([string]$value).ToLowerInvariant()
        $lookups[$lookup.Name] = "$($entity):$reference"
        if ($lookup.Self -and $entity -eq $Table.Name) { $parent = $reference }
    }
    $stateCode = [int]$Row['statecode']
    $statusCode = [int]$Row['statuscode']
    [pscustomobject]@{
        Id         = $id
        Key        = [string]$Row[$Table.Key]
        Hash       = $hash
        Lookups    = $lookups
        StateCode  = $stateCode
        StatusCode = $statusCode
        State      = "$stateCode/$statusCode"
        CreatedOn  = if ($Source -eq 'Desired') { $Row['overriddencreatedon'] } else { $Row['createdon'] }
        Parent     = $parent
    }
}

function Get-EquipmentRentalDatasetIndex {
    <#
    .SYNOPSIS
        Reads the IDs and natural keys of a generated dataset (or nothing, for an empty target) and its N:N pairs.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Model, [AllowEmptyString()][AllowNull()][string] $DatasetDirectory)

    $keys = @{}
    foreach ($table in $Model.Tables.Values) {
        $index = [Collections.Generic.Dictionary[string, string]]::new([StringComparer]::OrdinalIgnoreCase)
        if ($DatasetDirectory) {
            foreach ($row in Read-ErNdjson (Join-Path $DatasetDirectory $table.File)) { $index[([string]$row[$table.Id]).ToLowerInvariant()] = [string]$row[$table.Key] }
        }
        $keys[$table.Name] = $index
    }
    $pairs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    if ($DatasetDirectory) {
        foreach ($row in Read-ErNdjson (Join-Path $DatasetDirectory $Model.Intersect.File)) {
            [void]$pairs.Add("$($row[$Model.Intersect.Attribute1])|$($row[$Model.Intersect.Attribute2])".ToLowerInvariant())
        }
    }
    [pscustomobject]@{ Keys = $keys; Pairs = $pairs }
}

#endregion

#region Aggregates (manifest-shaped, computed from live fixture rows)

function script:New-ErAggregate {
    @{
        Rows = @{}; Counters = @{}; Sums = @{}; FirstPickup = $null; LastPickup = $null
        Rentals = [Collections.Generic.HashSet[string]]::new(); RentalsWithLines = [Collections.Generic.HashSet[string]]::new()
    }
}

function script:Add-ErCounter([hashtable] $Aggregate, [string] $Name, [decimal] $Value = 1) {
    if ($Aggregate.Counters.ContainsKey($Name)) { $Aggregate.Counters[$Name] += $Value } else { $Aggregate.Counters[$Name] = $Value }
}

function script:Add-ErAggregate([hashtable] $Aggregate, $Table, [Collections.IDictionary] $Row, $State) {
    if ($Aggregate.Rows.ContainsKey($Table.Name)) { $Aggregate.Rows[$Table.Name]++ } else { $Aggregate.Rows[$Table.Name] = 1 }
    $status = $Table.StatusLabels[$State.State]
    if (-not $status) { $status = "unknown $($State.State)" }
    switch ($Table.Name) {
        'account' { if ($State.Lookups['primarycontactid']) { Add-ErCounter $Aggregate 'account.withPrimaryContact' } }
        'contact' {
            $parent = $State.Lookups['parentcustomerid']
            if ($parent) { Add-ErCounter $Aggregate $(if ($parent.StartsWith('account:')) { 'contact.withParentAccount' } else { 'contact.withParentContact' }) }
        }
        'xrmt_equipment' { Add-ErCounter $Aggregate "xrmt_equipment.byStatus.$status" }
        'xrmt_rental' {
            Add-ErCounter $Aggregate "xrmt_rental.byStatus.$status"
            $customer = $State.Lookups['xrmt_customerid']
            if ($customer) { Add-ErCounter $Aggregate $(if ($customer.StartsWith('account:')) { 'xrmt_rental.accountCustomers' } else { 'xrmt_rental.contactCustomers' }) }
            Add-ErCounter $Aggregate 'xrmt_rental.totalAmount' ([decimal]$Row['xrmt_totalamount'])
            $pickup = [string]$Row['xrmt_pickupon']
            if ($pickup -and ($null -eq $Aggregate.FirstPickup -or [string]::CompareOrdinal($pickup, $Aggregate.FirstPickup) -lt 0)) { $Aggregate.FirstPickup = $pickup }
            if ($pickup -and ($null -eq $Aggregate.LastPickup -or [string]::CompareOrdinal($pickup, $Aggregate.LastPickup) -gt 0)) { $Aggregate.LastPickup = $pickup }
            [void]$Aggregate.Rentals.Add($State.Id)
        }
        'xrmt_rentalline' {
            Add-ErCounter $Aggregate 'xrmt_rentalline.quantity' ([decimal]$Row['xrmt_quantity'])
            # Calculated columns: Dataverse computes them on read, so these sums check the formulas end to end.
            Add-ErCounter $Aggregate 'xrmt_rentalline.days' ([decimal]$Row['xrmt_days'])
            Add-ErCounter $Aggregate 'xrmt_rentalline.lineTotal' ([decimal]$Row['xrmt_linetotal'])
            $rental = $State.Lookups['xrmt_rentalid']
            if ($rental) { [void]$Aggregate.RentalsWithLines.Add($rental.Substring($rental.IndexOf(':') + 1)) }
        }
    }
}

function script:Complete-ErAggregate([hashtable] $Aggregate, [int] $Pairs) {
    $tables = [ordered]@{}
    foreach ($name in $Aggregate.Rows.Keys) { $tables[$name] = [ordered]@{ rows = $Aggregate.Rows[$name] } }
    if ($Pairs) { $tables['xrmt_equipment_tag'] = [ordered]@{ rows = $Pairs } }
    $aggregates = [ordered]@{}
    foreach ($entry in $Aggregate.Counters.GetEnumerator()) {
        $path = $entry.Key.Split('.')
        $node = $aggregates
        for ($i = 0; $i -lt $path.Count - 1; $i++) {
            if (-not $node.Contains($path[$i])) { $node[$path[$i]] = [ordered]@{} }
            $node = $node[$path[$i]]
        }
        $node[$path[-1]] = $entry.Value
    }
    if ($Aggregate.Rentals.Count) {
        $withoutLines = 0
        foreach ($rental in $Aggregate.Rentals) { if (-not $Aggregate.RentalsWithLines.Contains($rental)) { $withoutLines++ } }
        if ($withoutLines) { $aggregates['xrmt_rental']['withoutLines'] = $withoutLines }
        $aggregates['xrmt_rental']['firstPickupOn'] = $Aggregate.FirstPickup
        $aggregates['xrmt_rental']['lastPickupOn'] = $Aggregate.LastPickup
    }
    [pscustomobject]@{ tables = $tables; aggregates = $aggregates }
}

function script:Get-ErLeaf([Collections.IDictionary] $Node, [string] $Prefix, [hashtable] $Into) {
    foreach ($key in $Node.Keys) {
        $value = $Node[$key]
        if ($value -is [Collections.IDictionary]) { Get-ErLeaf $value "$Prefix$key." $Into }
        else { $Into["$Prefix$key"] = $value }
    }
}

function script:Format-ErManifestValue([object] $Value) {
    if ($null -eq $Value) { return '<none>' }
    $number = [decimal]0
    if ($Value -is [decimal] -or $Value -is [int] -or $Value -is [long] -or $Value -is [double]) { return Format-ErCanonical ([decimal]$Value) 'decimal' }
    if ($Value -is [string] -and [decimal]::TryParse($Value, [Globalization.NumberStyles]::Float, $script:Invariant, [ref]$number)) { return Format-ErCanonical $number 'decimal' }
    [string]$Value
}

function Compare-EquipmentRentalManifest {
    <#
    .SYNOPSIS
        Compares row counts and aggregates computed from live fixture rows with a committed manifest, both ways.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][Collections.IDictionary] $Manifest, [Parameter(Mandatory)] $Live)

    $expected = @{}
    $observed = @{}
    foreach ($table in $Manifest['tables'].Keys) { $expected["tables.$table.rows"] = $Manifest['tables'][$table]['rows'] }
    foreach ($table in $Live.tables.Keys) { $observed["tables.$table.rows"] = $Live.tables[$table]['rows'] }
    Get-ErLeaf $Manifest['aggregates'] 'aggregates.' $expected
    Get-ErLeaf $Live.aggregates 'aggregates.' $observed
    foreach ($name in @($expected.Keys + $observed.Keys | Sort-Object -Unique)) {
        $want = Format-ErManifestValue $expected[$name]
        $have = Format-ErManifestValue $observed[$name]
        if ($want -cne $have) { "$name expected $want, found $have" }
    }
}

#endregion

#region Live scan

function script:Invoke-ErPagedQuery($Target, [string] $Uri, [scriptblock] $OnRow, [hashtable] $Statistics) {
    $next = $Uri
    while ($next) {
        $response = Invoke-ErWebApi $Target $next -Headers @{ Prefer = $script:ScanPreference } -Raw
        $Statistics.Requests++
        $document = [Text.Json.JsonDocument]::Parse($response.Content)
        try {
            foreach ($element in $document.RootElement.GetProperty('value').EnumerateArray()) { & $OnRow (ConvertFrom-ErJsonElement $element) }
            $link = [Text.Json.JsonElement]::new()
            $next = if ($document.RootElement.TryGetProperty('@odata.nextLink', [ref]$link)) { $link.GetString() } else { $null }
        }
        finally { $document.Dispose() }
    }
}

function script:New-ErLiveBuilder($Model, $Index) {
    $tables = [ordered]@{}
    foreach ($table in $Model.Tables.Values) {
        $tables[$table.Name] = [pscustomobject]@{
            Name    = $table.Name
            Rows    = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
            Seen    = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            Foreign = 0
            Read    = 0
            Ms      = 0
        }
    }
    @{
        Model = $Model; Index = $Index; Tables = $tables; Aggregate = New-ErAggregate
        Conflicts = [Collections.Generic.List[object]]::new()
        Pairs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase); ForeignPairs = 0
    }
}

function script:Add-ErLiveRow([hashtable] $Builder, $Table, [Collections.IDictionary] $Row) {
    $entry = $Builder.Tables[$Table.Name]
    $id = ([string]$Row[$Table.Id]).ToLowerInvariant()
    if (-not $entry.Seen.Add($id)) { return }
    $entry.Read++
    $key = [string]$Row[$Table.Key]
    $expected = $null
    $ownership = if ($Builder.Index.Keys[$Table.Name].TryGetValue($id, [ref]$expected)) {
        Get-EquipmentRentalRowOwnership -Table $Table.Name -Id $id -Key $key -ExpectedKey $expected
    }
    else { Get-EquipmentRentalRowOwnership -Table $Table.Name -Id $id -Key $key }
    switch ($ownership) {
        'Fixture' {
            $state = ConvertTo-EquipmentRentalRowState -Row $Row -Table $Table -Source Live
            $entry.Rows[$id] = $state
            Add-ErAggregate $Builder.Aggregate $Table $Row $state
        }
        'Conflict' { $Builder.Conflicts.Add([pscustomobject]@{ Table = $Table.Name; Id = $id; Key = $key }) }
        default { $entry.Foreign++ }
    }
}

function script:Add-ErLivePair([hashtable] $Builder, [Collections.IDictionary] $Row) {
    # N:N pairs count as fixture pairs only when both ends are fixture rows.
    $intersect = $Builder.Model.Intersect
    $left = ([string]$Row[$intersect.Attribute1]).ToLowerInvariant()
    $right = ([string]$Row[$intersect.Attribute2]).ToLowerInvariant()
    if ($Builder.Tables[$intersect.Entity1].Rows.ContainsKey($left) -and $Builder.Tables[$intersect.Entity2].Rows.ContainsKey($right)) {
        [void]$Builder.Pairs.Add("$left|$right")
    }
    else { $Builder.ForeignPairs++ }
}

function script:Complete-ErLiveBuilder([hashtable] $Builder, [int] $Requests, [long] $Ms) {
    $tables = [ordered]@{}
    foreach ($entry in $Builder.Tables.Values) {
        $tables[$entry.Name] = [pscustomobject]@{ Name = $entry.Name; Rows = $entry.Rows; Foreign = $entry.Foreign; Read = $entry.Read; Ms = $entry.Ms }
    }
    [pscustomobject]@{
        Tables       = $tables
        Pairs        = $Builder.Pairs
        ForeignPairs = $Builder.ForeignPairs
        Conflicts    = $Builder.Conflicts
        Aggregates   = Complete-ErAggregate $Builder.Aggregate $Builder.Pairs.Count
        Requests     = $Requests
        Ms           = $Ms
    }
}

function New-EquipmentRentalLiveState {
    <#
    .SYNOPSIS
        Classifies rows in Web API read shape exactly as Get-EquipmentRentalLiveState does, without Dataverse.
        Used by the offline tests to simulate an environment.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Index,
        # Table logical name -> rows (dictionaries).
        [Collections.IDictionary] $Rows = @{},
        # Intersect rows with xrmt_equipmentid and xrmt_tagid.
        [object[]] $Pairs = @()
    )
    $builder = New-ErLiveBuilder $Model $Index
    foreach ($table in $Model.Tables.Values) {
        if ($Rows.Contains($table.Name)) { foreach ($row in $Rows[$table.Name]) { Add-ErLiveRow $builder $table $row } }
    }
    foreach ($pair in $Pairs) { Add-ErLivePair $builder $pair }
    Complete-ErLiveBuilder $builder 0 0
}

function Get-EquipmentRentalLiveState {
    <#
    .SYNOPSIS
        Streams the candidate rows of every sample table and classifies each one as Fixture, Conflict or Foreign.
    .DESCRIPTION
        Custom tables are scanned completely. Account and contact are scanned by fixture key shape, plus a lookup of
        every target ID, so that a foreign row sitting at a fixture ID is found too. Only Fixture rows are kept (as
        row states), together with manifest-shaped aggregates over them. Conflicts are collected with table, ID and
        key only. Read-only: GET requests exclusively.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Target,
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Index,
        [int] $IdsPerQuery = 50
    )

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $statistics = @{ Requests = 0 }
    $builder = New-ErLiveBuilder $Model $Index
    foreach ($table in $Model.Tables.Values) {
        $tableWatch = [Diagnostics.Stopwatch]::StartNew()
        $select = (@($table.Id) + @($table.Data | ForEach-Object Name) + @($table.Lookups | ForEach-Object Property) + 'statecode', 'statuscode', 'createdon' + $table.Calculated) -join ','
        $uris = [Collections.Generic.List[string]]::new()
        if ($table.Filter) {
            $uris.Add("$($table.EntitySet)?`$select=$select&`$filter=$($table.Filter)")
            $ids = @($Index.Keys[$table.Name].Keys)
            for ($i = 0; $i -lt $ids.Count; $i += $IdsPerQuery) {
                $chunk = ($ids[$i..([Math]::Min($ids.Count, $i + $IdsPerQuery) - 1)] | ForEach-Object { "'$_'" }) -join ','
                $uris.Add("$($table.EntitySet)?`$select=$select&`$filter=Microsoft.Dynamics.CRM.In(PropertyName='$($table.Id)',PropertyValues=[$chunk])")
            }
        }
        else { $uris.Add("$($table.EntitySet)?`$select=$select") }
        foreach ($uri in $uris) { Invoke-ErPagedQuery $Target $uri { param($row) Add-ErLiveRow $builder $table $row } $statistics }
        $builder.Tables[$table.Name].Ms = $tableWatch.ElapsedMilliseconds
    }
    $intersect = $Model.Intersect
    Invoke-ErPagedQuery $Target "$($intersect.EntitySet)?`$select=$($intersect.Attribute1),$($intersect.Attribute2)" { param($row) Add-ErLivePair $builder $row } $statistics
    Complete-ErLiveBuilder $builder $statistics.Requests $watch.ElapsedMilliseconds
}
#endregion

#region Plan

function New-EquipmentRentalProvisioningPlan {
    <#
    .SYNOPSIS
        Compares the target dataset with the live fixture rows and decides every write, without writing anything.
    .DESCRIPTION
        Per table:
          Creates/Updates  rows to upsert; an existing row is updated only when a written column, a lookup or an
                           active state differs, so a converged environment produces no writes at all.
          States           rows whose desired state is inactive. Dataverse rejects an inactive state on create (and
                           fails the whole UpsertMultiple chunk), so upserts never carry it; a later update sets it.
          Deferred         lookups written after their target exists (account.primarycontactid).
          Clears           lookups to empty. A null @odata.bind is rejected, so these are DELETE .../$ref requests.
          Removals         fixture rows that are not part of the target, children first and leaves first.
          Drift            rows whose createdon differs from overriddencreatedon. Dataverse honors that column on
                           create only, so drift cannot be repaired by an update; verification reports it.
        -DatasetDirectory empty or $null plans the removal of every fixture row (cleanup).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Model,
        [AllowEmptyString()][AllowNull()][string] $DatasetDirectory,
        [Parameter(Mandatory)] $Live,
        [Parameter(Mandatory)] $Index
    )

    $tables = [ordered]@{}
    foreach ($table in $Model.Tables.Values) {
        $present = $Live.Tables[$table.Name].Rows
        $creates = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $upserts = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $deferred = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        $states = [Collections.Generic.List[object]]::new()
        $clears = [Collections.Generic.List[object]]::new()
        $drift = [Collections.Generic.List[string]]::new()
        $parents = @{}
        $unchanged = 0
        $updates = 0
        $target = 0
        if ($DatasetDirectory) {
            foreach ($row in Read-ErNdjson (Join-Path $DatasetDirectory $table.File)) {
                $desired = ConvertTo-EquipmentRentalRowState -Row $row -Table $table -Source Desired
                $target++
                if ($desired.Parent) { $parents[$desired.Id] = $desired.Parent }
                $current = $null
                if (-not $present.TryGetValue($desired.Id, [ref]$current)) {
                    [void]$creates.Add($desired.Id)
                    [void]$upserts.Add($desired.Id)
                    if ($desired.StateCode -ne 0) { $states.Add([pscustomobject]@{ Id = $desired.Id; StateCode = $desired.StateCode; StatusCode = $desired.StatusCode }) }
                    foreach ($lookup in $table.Lookups | Where-Object Deferred) { if ($desired.Lookups[$lookup.Name]) { [void]$deferred.Add($desired.Id) } }
                    continue
                }
                $needsUpsert = $desired.Hash -ne $current.Hash -or ($desired.StateCode -eq 0 -and $desired.State -ne $current.State)
                foreach ($lookup in $table.Lookups) {
                    $want = $desired.Lookups[$lookup.Name]
                    $have = $current.Lookups[$lookup.Name]
                    if ($null -eq $want) {
                        if ($null -ne $have) {
                            $entity = $have.Substring(0, $have.IndexOf(':'))
                            $clears.Add([pscustomobject]@{ Id = $desired.Id; Lookup = $lookup.Name; Navigation = $lookup.Navigation[$entity] })
                        }
                    }
                    elseif ($want -ne $have) {
                        if ($lookup.Deferred) { [void]$deferred.Add($desired.Id) } else { $needsUpsert = $true }
                    }
                }
                if ($needsUpsert) { [void]$upserts.Add($desired.Id); $updates++ } else { $unchanged++ }
                if ($desired.StateCode -ne 0 -and $desired.State -ne $current.State) {
                    $states.Add([pscustomobject]@{ Id = $desired.Id; StateCode = $desired.StateCode; StatusCode = $desired.StatusCode })
                }
                if ($desired.CreatedOn -and $current.CreatedOn -ne $desired.CreatedOn) { $drift.Add($desired.Id) }
            }
        }

        # Upsert self-referencing tables parents first: level = distance to the root within the target rows.
        $levels = @{}
        $maxLevel = 0
        if ($table.HasSelf) {
            foreach ($id in $upserts) {
                $level = 0
                $current = $id
                while ($parents.ContainsKey($current)) { $level++; $current = $parents[$current]; if ($level -gt 64) { throw "$($table.Name): parent cycle at $id." } }
                $levels[$id] = $level
                if ($level -gt $maxLevel) { $maxLevel = $level }
            }
        }

        # Remove fixture rows outside the target, leaves first for self-referencing tables (parents from live rows).
        $removals = [Collections.Generic.List[string]]::new()
        $removalLevels = @{}
        $orphans = @($present.Keys | Where-Object { -not $Index.Keys[$table.Name].ContainsKey($_) })
        if ($table.HasSelf -and $orphans.Count -gt 1) {
            $depth = @{}
            foreach ($id in $orphans) {
                $level = 0
                $current = $present[$id].Parent
                while ($current -and $present.ContainsKey($current)) { $level++; $current = $present[$current].Parent; if ($level -gt 64) { break } }
                $depth[$id] = $level
            }
            $orphans = @($orphans | Sort-Object -Property @{ Expression = { $depth[$_] }; Descending = $true }, @{ Expression = { $_ } })
            $removalLevels = $depth
        }
        else { $orphans = @($orphans | Sort-Object) }
        foreach ($id in $orphans) { $removals.Add($id) }

        $tables[$table.Name] = [pscustomobject]@{
            Name      = $table.Name
            Target    = $target
            Live      = $present.Count
            Creates   = $creates
            Upserts   = $upserts
            Updates   = $updates
            Unchanged = $unchanged
            States    = $states
            Deferred  = $deferred
            Clears    = $clears
            Removals  = $removals
            RemovalLevels = $removalLevels
            Drift     = $drift
            Levels    = $levels
            MaxLevel  = $maxLevel
            Foreign   = $Live.Tables[$table.Name].Foreign
        }
    }

    $associate = [Collections.Generic.List[string]]::new()
    $disassociate = [Collections.Generic.List[string]]::new()
    foreach ($pair in $Index.Pairs) { if (-not $Live.Pairs.Contains($pair)) { $associate.Add($pair) } }
    foreach ($pair in $Live.Pairs) { if (-not $Index.Pairs.Contains($pair)) { $disassociate.Add($pair) } }
    $associate.Sort([StringComparer]::Ordinal)
    $disassociate.Sort([StringComparer]::Ordinal)

    $writes = $associate.Count + $disassociate.Count
    foreach ($entry in $tables.Values) { $writes += $entry.Upserts.Count + $entry.States.Count + $entry.Deferred.Count + $entry.Clears.Count + $entry.Removals.Count }
    [pscustomobject]@{
        Tables       = $tables
        Associate    = $associate
        Disassociate = $disassociate
        Conflicts    = $Live.Conflicts
        Writes       = $writes
        Drift        = (@($tables.Values | ForEach-Object { $_.Drift.Count }) | Measure-Object -Sum).Sum
    }
}

function Format-EquipmentRentalPlan {
    <#
    .SYNOPSIS
        One row per table: what exists and what the plan would write.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Plan)
    foreach ($entry in $Plan.Tables.Values) {
        [pscustomobject]@{
            Table = $entry.Name; Target = $entry.Target; Present = $entry.Live; Foreign = $entry.Foreign
            Create = $entry.Creates.Count; Update = $entry.Updates; Unchanged = $entry.Unchanged
            State = $entry.States.Count; Deferred = $entry.Deferred.Count; Clear = $entry.Clears.Count; Remove = $entry.Removals.Count; Drift = $entry.Drift.Count
        }
    }
    [pscustomobject]@{
        Table = 'xrmt_equipment_tag (N:N)'; Target = $null; Present = $null; Foreign = $null
        Create = $Plan.Associate.Count; Update = 0; Unchanged = $null; State = 0; Deferred = 0; Clear = 0; Remove = $Plan.Disassociate.Count; Drift = 0
    }
}

#endregion

#region Stages

function Get-EquipmentRentalStage {
    <#
    .SYNOPSIS
        Orders the planned writes into stages. Each stage uses one operation on one table, so its transport, chunk
        size and concurrency come from the settings for that table and operation.
    .DESCRIPTION
        1. Upsert reference tables, accounts (without primarycontactid), contacts and equipment. Self-referencing
           tables are split into one stage per hierarchy level, so parents exist before children are written.
        2. Update the deferred lookups (account.primarycontactid), now that contacts exist.
        3. Associate equipment with tags.
        4. Upsert rentals and rental lines.
        5. Clear lookups that must become empty.
        6. Set inactive states, after every row exists and its data is final.
        7. Disassociate pairs and delete removed rows, children first. Removals in self-referencing tables are
           split by depth, leaves first, because rows in one stage are written concurrently.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Plan)

    $stages = [Collections.Generic.List[object]]::new()
    function Add-Stage([string] $Kind, [string] $Table, [string] $Operation, [int] $Count, $Level = $null) {
        if ($Count -le 0) { return }
        $name = "$Kind $Table"
        if ($null -ne $Level) { $name += " L$Level" }
        $stages.Add([pscustomobject]@{ Name = $name; Kind = $Kind; Table = $Table; Operation = $Operation; Level = $Level; Count = $Count })
    }
    function Add-Upsert([string] $Table) {
        $entry = $Plan.Tables[$Table]
        if ($entry.Levels.Count) {
            for ($level = 0; $level -le $entry.MaxLevel; $level++) {
                Add-Stage 'Upsert' $Table 'Upsert' @($entry.Levels.Values | Where-Object { $_ -eq $level }).Count $level
            }
        }
        else { Add-Stage 'Upsert' $Table 'Upsert' $entry.Upserts.Count }
    }

    foreach ($table in $script:UpsertOrder | Select-Object -First 6) { Add-Upsert $table }
    foreach ($table in $script:DeferredLookups.Keys | Sort-Object) { Add-Stage 'Deferred' $table 'Update' $Plan.Tables[$table].Deferred.Count }
    Add-Stage 'Associate' 'xrmt_equipment_tag' 'Associate' $Plan.Associate.Count
    foreach ($table in $script:UpsertOrder | Select-Object -Skip 6) { Add-Upsert $table }
    foreach ($table in $script:UpsertOrder) { Add-Stage 'ClearLookup' $table 'ClearLookup' $Plan.Tables[$table].Clears.Count }
    foreach ($table in $script:UpsertOrder) { Add-Stage 'State' $table 'Update' $Plan.Tables[$table].States.Count }
    Add-Stage 'Disassociate' 'xrmt_equipment_tag' 'Disassociate' $Plan.Disassociate.Count
    foreach ($table in $script:RemoveOrder) {
        $entry = $Plan.Tables[$table]
        if ($entry.RemovalLevels.Count) {
            $levels = @($entry.RemovalLevels.Values | Sort-Object -Unique -Descending)
            foreach ($level in $levels) { Add-Stage 'Delete' $table 'Delete' @($entry.RemovalLevels.Values | Where-Object { $_ -eq $level }).Count $level }
        }
        else { Add-Stage 'Delete' $table 'Delete' $entry.Removals.Count }
    }
    $stages.ToArray()
}

function script:ConvertTo-ErBind($Model, [string] $Reference) {
    $separator = $Reference.IndexOf(':')
    "/$($Model.EntitySets[$Reference.Substring(0, $separator)])($($Reference.Substring($separator + 1)))"
}

function New-EquipmentRentalUpsertBody {
    <#
    .SYNOPSIS
        Builds the Web API write body for one generated row.
    .DESCRIPTION
        Written: data columns (nulls included, so an emptied text column is emptied), non-deferred lookups that have
        a value (as @odata.bind on the navigation property of the referenced table), statecode/statuscode only when
        the row is active, and overriddencreatedon only for creates. Never written: the primary key (it is in the
        URL, or added by the executor for bulk transports), calculated columns, empty lookups (cleared by DELETE
        $ref) and inactive states (rejected on create; set by the State stage).
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Table,
        [Parameter(Mandatory)][Collections.IDictionary] $Row,
        [switch] $Create
    )
    $body = [ordered]@{}
    foreach ($column in $Table.Data) { $body[$column.Name] = $Row[$column.Name] }
    foreach ($lookup in $Table.Lookups) {
        if ($lookup.Deferred) { continue }
        $state = $Row[$lookup.Property]
        if ($null -eq $state -or "$state" -eq '') { continue }
        $entity = $Row["$($lookup.Property)$script:LookupAnnotation"]
        if (-not $entity) { $entity = $lookup.Targets[0] }
        $body["$($lookup.Navigation[$entity])@odata.bind"] = ConvertTo-ErBind $Model "$($entity):$(([string]$state).ToLowerInvariant())"
    }
    if ([int]$Row['statecode'] -eq 0) {
        $body['statecode'] = 0
        $body['statuscode'] = [int]$Row['statuscode']
    }
    if ($Create -and $null -ne $Row['overriddencreatedon']) { $body['overriddencreatedon'] = $Row['overriddencreatedon'] }
    $body
}

function Get-EquipmentRentalStageItem {
    <#
    .SYNOPSIS
        Streams the requests of one stage as { Id, Method, Uri, Body, Headers }. Row bodies are read from the
        dataset files one line at a time, so memory does not grow with the stage.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Plan,
        [Parameter(Mandatory)] $Stage,
        [AllowEmptyString()][AllowNull()][string] $DatasetDirectory,
        # Organization URL; association bodies need absolute @odata.id references.
        [Parameter(Mandatory)][string] $BaseUrl
    )

    $ifMatch = @{ 'If-Match' = '*' }
    $intersect = $Model.Intersect
    $table = if ($Stage.Table -ne $intersect.Name) { $Model.Tables[$Stage.Table] } else { $null }
    $entry = if ($table) { $Plan.Tables[$Stage.Table] } else { $null }
    switch ($Stage.Kind) {
        'Upsert' {
            foreach ($row in Read-ErNdjson (Join-Path $DatasetDirectory $table.File)) {
                $id = ([string]$row[$table.Id]).ToLowerInvariant()
                if (-not $entry.Upserts.Contains($id)) { continue }
                if ($null -ne $Stage.Level -and $entry.Levels[$id] -ne $Stage.Level) { continue }
                $body = New-EquipmentRentalUpsertBody -Model $Model -Table $table -Row $row -Create:($entry.Creates.Contains($id))
                [pscustomobject]@{ Id = $id; Method = 'PATCH'; Uri = "$($table.EntitySet)($id)"; Body = $body; Headers = $null }
            }
        }
        'Deferred' {
            foreach ($row in Read-ErNdjson (Join-Path $DatasetDirectory $table.File)) {
                $id = ([string]$row[$table.Id]).ToLowerInvariant()
                if (-not $entry.Deferred.Contains($id)) { continue }
                $body = [ordered]@{}
                foreach ($lookup in $table.Lookups | Where-Object Deferred) {
                    $value = $row[$lookup.Property]
                    if ($null -eq $value) { continue }
                    $entity = $row["$($lookup.Property)$script:LookupAnnotation"]
                    if (-not $entity) { $entity = $lookup.Targets[0] }
                    $body["$($lookup.Navigation[$entity])@odata.bind"] = ConvertTo-ErBind $Model "$($entity):$(([string]$value).ToLowerInvariant())"
                }
                [pscustomobject]@{ Id = $id; Method = 'PATCH'; Uri = "$($table.EntitySet)($id)"; Body = $body; Headers = $ifMatch }
            }
        }
        'Associate' {
            $left = $Model.EntitySets[$intersect.Entity1]
            $right = $Model.EntitySets[$intersect.Entity2]
            foreach ($pair in $Plan.Associate) {
                $ids = $pair.Split('|')
                [pscustomobject]@{
                    Id = $pair; Method = 'POST'; Uri = "$left($($ids[0]))/$($intersect.Navigation)/`$ref"
                    Body = [ordered]@{ '@odata.id' = "$($BaseUrl)api/data/v9.2/$right($($ids[1]))" }; Headers = $null
                }
            }
        }
        'ClearLookup' {
            foreach ($clear in $entry.Clears) {
                [pscustomobject]@{ Id = $clear.Id; Method = 'DELETE'; Uri = "$($table.EntitySet)($($clear.Id))/$($clear.Navigation)/`$ref"; Body = $null; Headers = $null }
            }
        }
        'State' {
            foreach ($state in $entry.States) {
                [pscustomobject]@{
                    Id = $state.Id; Method = 'PATCH'; Uri = "$($table.EntitySet)($($state.Id))"
                    Body = [ordered]@{ statecode = $state.StateCode; statuscode = $state.StatusCode }; Headers = $ifMatch
                }
            }
        }
        'Disassociate' {
            $left = $Model.EntitySets[$intersect.Entity1]
            foreach ($pair in $Plan.Disassociate) {
                $ids = $pair.Split('|')
                [pscustomobject]@{ Id = $pair; Method = 'DELETE'; Uri = "$left($($ids[0]))/$($intersect.Navigation)($($ids[1]))/`$ref"; Body = $null; Headers = $null }
            }
        }
        'Delete' {
            foreach ($id in $entry.Removals) {
                if ($null -ne $Stage.Level -and $entry.RemovalLevels[$id] -ne $Stage.Level) { continue }
                [pscustomobject]@{ Id = $id; Method = 'DELETE'; Uri = "$($table.EntitySet)($id)"; Body = $null; Headers = $null }
            }
        }
        default { throw "Unknown stage kind '$($Stage.Kind)'." }
    }
}

#endregion

#region Write execution

function Get-EquipmentRentalFailureKind {
    <#
    .SYNOPSIS
        Classifies a write failure: NotFound (the row or pair does not exist), Rejected (Dataverse answered with an
        error, so nothing was written for that request) or Ambiguous (no definitive answer: timeout, cancellation,
        transport failure; the write may or may not have happened).
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([AllowEmptyString()][string] $Message)
    if ($Message -match '0x80040217|\b404\b|Does Not Exist') { return 'NotFound' }
    if ($Message -match '0x8[0-9A-Fa-f]{7}') { return 'Rejected' }
    'Ambiguous'
}

function Format-EquipmentRentalError {
    <#
    .SYNOPSIS
        Shortens a Dataverse error to one line without stack traces, request bodies or headers.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([AllowEmptyString()][string] $Message, [int] $MaximumLength = 500)
    $parts = $Message -split '---->', 2
    $text = ($parts[0] -replace '\s+', ' ').Trim()
    $text = $text -replace ',? For more information on this error please follow this help link \S+', ''
    # Payload errors (0x80048d19) name the offending value only in the first inner exception; keep that line.
    if ($parts.Count -gt 1 -and $parts[1] -match 'InnerException\s*:\s*[\w.]+Exception:\s*(?<inner>[^\r\n]+?)(?:\s*--->|\r|\n|$)') {
        $text += " ($($Matches.inner.Trim()))"
    }
    $text = $text -replace '(?i)(bearer\s+)[A-Za-z0-9\-._~+/]+=*', '$1***'
    if ($text.Length -gt $MaximumLength) { $text = $text.Substring(0, $MaximumLength - 1) + '…' }
    $text
}

function script:Get-ErProperty([object] $Object, [string] $Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { $property.Value } else { $null }
}

function Get-EquipmentRentalFailedId {
    <#
    .SYNOPSIS
        Maps a PSDataverse error record to the stage item IDs it concerns, or returns $null when it cannot.
    .DESCRIPTION
        Bulk commands report a MultipleOperationFailureContext (input rows, or zero-based StartIndex/EndIndex).
        Invoke-DataverseRequest reports an OperationException carrying the operation, whose ContentId is the item's
        1-based position in the stage, or a BatchException carrying the whole change set.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][Management.Automation.ErrorRecord] $ErrorRecord,
        [Parameter(Mandatory)][AllowEmptyCollection()][Collections.Generic.List[string]] $Ids,
        [string] $IdColumn
    )

    function Resolve-Context($context) {
        if ($null -eq $context -or $null -eq $context.PSObject.Properties['StartIndex']) { return $null }
        $rows = @(Get-ErProperty $context 'InputRows')
        if ($IdColumn -and $rows.Count -and $rows[0] -is [Collections.IDictionary]) {
            return , @($rows | ForEach-Object { ([string]$_[$IdColumn]).ToLowerInvariant() })
        }
        , @(for ($i = [int]$context.StartIndex; $i -le [int]$context.EndIndex -and $i -lt $Ids.Count; $i++) { $Ids[$i] })
    }
    function Resolve-ContentId($contentId) {
        $index = 0
        if ([int]::TryParse([string]$contentId, [ref]$index) -and $index -ge 1 -and $index -le $Ids.Count) { return $Ids[$index - 1] }
        $null
    }

    $resolved = Resolve-Context $ErrorRecord.TargetObject
    if ($null -ne $resolved) { return $resolved }
    $exception = $ErrorRecord.Exception
    while ($exception) {
        $operation = Get-ErProperty $exception 'Operation'
        if ($operation) {
            $resolved = Resolve-Context (Get-ErProperty $operation 'FailureContext')
            if ($null -ne $resolved) { return $resolved }
            $id = Resolve-ContentId (Get-ErProperty $operation 'ContentId')
            if ($id) { return $id }
        }
        $batch = Get-ErProperty $exception 'Batch'
        if ($batch) {
            $operations = Get-ErProperty (Get-ErProperty $batch 'ChangeSet') 'Operations'
            $ids = @(foreach ($item in @($operations)) { Resolve-ContentId (Get-ErProperty $item 'ContentId') })
            if ($ids.Count) { return $ids }
        }
        $exception = $exception.InnerException
    }
    $null
}

function Invoke-EquipmentRentalWriteStage {
    <#
    .SYNOPSIS
        Streams one stage's items through the configured PSDataverse transport and accounts for every item.
    .DESCRIPTION
        UpsertMultiple/UpdateMultiple: rows are piped into PSDataverse's bulk command, which chunks them.
        Batch: operations are piped into Invoke-DataverseRequest -BatchSize <ChunkSize> (one change set per chunk).
        Request: operations are piped into Invoke-DataverseRequest as individual requests.
        PSDataverse never retries writes. Every item ends up Succeeded, Rejected, NotFound or Ambiguous; items an
        error cannot be mapped to, or that were in flight when the command stopped, are Ambiguous. NotFound is a
        success for deletes and disassociations (the goal is absence).
    #>
    [CmdletBinding(SupportsShouldProcess)]
    param(
        [Parameter(Mandatory)] $Target,
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Plan,
        [Parameter(Mandatory)] $Stage,
        [Parameter(Mandatory)] $Settings,
        [AllowEmptyString()][AllowNull()][string] $DatasetDirectory,
        [int] $MaximumErrors = 20
    )

    $setting = Get-EquipmentRentalStageSetting -Settings $Settings -Table $Stage.Table -Operation $Stage.Operation
    $table = if ($Model.Tables.Contains($Stage.Table)) { $Model.Tables[$Stage.Table] } else { $null }
    $idColumn = if ($table) { $table.Id } else { $null }
    $ids = [Collections.Generic.List[string]]::new()
    $confirmed = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    $errors = [Collections.Generic.List[object]]::new()
    $failed = @{}
    $errs = [Collections.Generic.List[object]]::new()
    $terminating = $null
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $items = { Get-EquipmentRentalStageItem -Model $Model -Plan $Plan -Stage $Stage -DatasetDirectory $DatasetDirectory -BaseUrl $Target.Url }
    $bulk = $setting.Transport -like '*Multiple'
    if ($bulk -and $Stage.Kind -notin 'Upsert', 'Deferred', 'State') { throw "Stage $($Stage.Name) cannot use $($setting.Transport)." }

    if ($PSCmdlet.ShouldProcess("$($Stage.Count) item(s) via $($setting.Transport)", $Stage.Name)) {
        try {
            if ($bulk) {
                & $items | ForEach-Object {
                    $ids.Add($_.Id)
                    $row = [ordered]@{ $idColumn = $_.Id }
                    foreach ($key in $_.Body.Keys) { $row[$key] = $_.Body[$key] }
                    $row
                } | & "Invoke-Dataverse$($setting.Transport)" -TableSetName $table.EntitySet -TableLogicalName $table.Name `
                    -ChunkSize $setting.ChunkSize -MaxDop $setting.MaxDop -Connection $Target.Connection `
                    -ErrorVariable +errs -ErrorAction SilentlyContinue -Confirm:$false | Out-Null
            }
            else {
                $batchSize = if ($setting.Transport -eq 'Batch') { $setting.ChunkSize } else { 0 }
                & $items | ForEach-Object {
                    $ids.Add($_.Id)
                    $operation = [ordered]@{ ContentId = [string]$ids.Count; Method = $_.Method; Uri = $_.Uri }
                    if ($null -ne $_.Body) { $operation.Value = $_.Body }
                    if ($_.Headers) { $operation.Headers = $_.Headers }
                    $operation
                } | Invoke-DataverseRequest -BatchSize $batchSize -MaxDop $setting.MaxDop -Connection $Target.Connection `
                    -ErrorVariable +errs -ErrorAction SilentlyContinue | ForEach-Object {
                    $response = $_
                    $operations = Get-ErProperty (Get-ErProperty $response 'ChangeSet') 'Operations'
                    if ($operations) {
                        $successful = Get-ErProperty (Get-ErProperty $response 'Response') 'IsSuccessful'
                        if ($successful -ne $false) {
                            foreach ($operation in @($operations)) {
                                $index = [int](Get-ErProperty $operation 'ContentId')
                                if ($index -ge 1 -and $index -le $ids.Count) { [void]$confirmed.Add($ids[$index - 1]) }
                            }
                        }
                    }
                    elseif ($null -eq (Get-ErProperty $response 'Error') -or "$(Get-ErProperty $response 'Error')" -eq '') {
                        $index = 0
                        if ([int]::TryParse([string](Get-ErProperty $response 'ContentId'), [ref]$index) -and $index -ge 1 -and $index -le $ids.Count) {
                            [void]$confirmed.Add($ids[$index - 1])
                        }
                    }
                }
            }
        }
        catch { $terminating = $_ }
    }
    else { return }

    $unmapped = [Collections.Generic.List[string]]::new()
    $records = @($errs | Where-Object { $_ -is [Management.Automation.ErrorRecord] })
    if ($terminating) { $records += $terminating }
    foreach ($record in $records) {
        $message = Format-EquipmentRentalError $record.Exception.Message
        $kind = if ($record -eq $terminating) { 'Ambiguous' } else { Get-EquipmentRentalFailureKind $record.Exception.Message }
        $mapped = Get-EquipmentRentalFailedId -ErrorRecord $record -Ids $ids -IdColumn $idColumn
        if ($null -eq $mapped -or $record -eq $terminating) { $unmapped.Add($message); if ($errors.Count -lt $MaximumErrors) { $errors.Add([pscustomobject]@{ Id = $null; Kind = $kind; Message = $message }) }; continue }
        foreach ($id in $mapped) {
            if (-not $failed.ContainsKey($id) -or $failed[$id] -eq 'NotFound') { $failed[$id] = $kind }
            if ($errors.Count -lt $MaximumErrors) { $errors.Add([pscustomobject]@{ Id = $id; Kind = $kind; Message = $message }) }
        }
    }

    $counts = @{ Succeeded = 0; Rejected = 0; Ambiguous = 0; NotFound = 0 }
    $absenceIsSuccess = $Stage.Kind -in 'Delete', 'Disassociate'
    # Bulk commands report failures only; Request/Batch also confirm successes. Without confirmations, an unmapped
    # error or a stopped command leaves every unaccounted item ambiguous.
    $trustSilence = $bulk -and -not $unmapped.Count -and -not $terminating
    foreach ($id in $ids) {
        if ($failed.ContainsKey($id)) {
            $kind = $failed[$id]
            if ($kind -eq 'NotFound' -and $absenceIsSuccess) { $counts.NotFound++; $counts.Succeeded++ } else { $counts[$kind]++ }
        }
        elseif ($confirmed.Contains($id) -or $trustSilence) { $counts.Succeeded++ }
        elseif (-not $bulk -and -not $unmapped.Count -and -not $terminating) { $counts.Succeeded++ }
        else { $counts.Ambiguous++ }
    }
    # Items never produced because the command stopped early are ambiguous too.
    if ($ids.Count -lt $Stage.Count -and $terminating) { $counts.Ambiguous += $Stage.Count - $ids.Count }

    $seconds = [Math]::Max($watch.Elapsed.TotalSeconds, 0.001)
    [pscustomobject]@{
        Stage         = $Stage.Name
        Table         = $Stage.Table
        Operation     = $Stage.Operation
        Transport     = $setting.Transport
        ChunkSize     = $setting.ChunkSize
        MaxDop        = $setting.MaxDop
        Rows          = $Stage.Count
        Succeeded     = $counts.Succeeded
        Rejected      = $counts.Rejected
        Ambiguous     = $counts.Ambiguous
        NotFound      = $counts.NotFound
        Ms            = [long]$watch.ElapsedMilliseconds
        RowsPerSecond = [Math]::Round($ids.Count / $seconds, 1)
        Errors        = $errors.ToArray()
        Failed        = $counts.Rejected + $counts.Ambiguous + $(if ($absenceIsSuccess) { 0 } else { $counts.NotFound })
    }
}

#endregion

#region Foreign references

function script:ConvertTo-ErLowerId([object] $Value) { if ($null -eq $Value) { '' } else { ([string]$Value).ToLowerInvariant() } }

# Rows Dataverse creates and maintains as part of a fixture row's own lifecycle. A reference from one of these is
# allowed only when Test accepts the row; Test receives the row and a context with RemovalIds (every ID the plan
# deletes, lower case) and UserId (the verified provisioning identity, lower case). Rows of these tables that Test
# rejects, and rows of every other table, block the delete.
$script:SystemDependents = @{
    # The fixed addresses Dataverse creates with every account (1-2) and contact (1-3), under the identity that
    # created the parent, and deletes with it (parental cascade). Other address numbers are user data.
    customeraddress      = @{ Columns = @('addressnumber', '_createdby_value'); Test = {
            param($Row, $Context) (Get-ErProperty $Row 'addressnumber') -in 1, 2, 3 -and (ConvertTo-ErLowerId (Get-ErProperty $Row '_createdby_value')) -eq $Context.UserId } }
    # Activity feed auto-posts (source 1) on the deleted row's own wall; they cascade with it. Manual (2) and
    # ActionHub (3) posts are user data. Comments and likes on allowed posts are checked separately.
    post                 = @{ Columns = @('source'); Test = { param($Row, $Context) (Get-ErProperty $Row 'source') -eq 1 } }
    # Recycle-bin entries recording an earlier delete of the same deterministic ID by the provisioning identity. They
    # are not cascaded (NoCascade) and stay intact. Entries recorded for anyone else block.
    deleteditemreference = @{ Columns = @('_createdby_value'); Test = {
            param($Row, $Context) (ConvertTo-ErLowerId (Get-ErProperty $Row '_createdby_value')) -eq $Context.UserId } }
    # Activity feed roles: allowed only when the role's post is an auto-post on the wall of a row being deleted.
    # A mention from any other post (manual, or on an unrelated record's wall) blocks.
    postrole             = @{ Columns = @(); Test = {
            param($Row, $Context) (Get-ErProperty $Row 'post.source') -eq 1 -and $Context.RemovalIds.Contains((ConvertTo-ErLowerId (Get-ErProperty $Row 'post.regardingobjectid'))) } }
    # The activity feed index of the deleted row itself (one per regarding record); the posts it indexes are
    # checked through the post table.
    postregarding        = @{ Columns = @('regardingobjectid'); Test = {
            param($Row, $Context) $Context.RemovalIds.Contains((ConvertTo-ErLowerId (Get-ErProperty $Row 'regardingobjectid'))) } }
}

# Tables that refuse RetrieveMultiple (0x80040800) but can be read through a FetchXML link-entity from the deleted
# table. Columns and Link are added to the join; every joined row is classified like any other reference. There is
# no rule for subscriptionmanuallytrackedobject (Outlook tracking of a contact), so any such row blocks.
$script:JoinedSystemTables = @{
    postrole                          = @{ Columns = @('type'); Link = '<link-entity name="post" from="postid" to="postid" link-type="outer" alias="post"><attribute name="source" /><attribute name="regardingobjectid" /></link-entity>' }
    postregarding                     = @{ Columns = @('regardingobjectid'); Link = '' }
    subscriptionmanuallytrackedobject = @{ Columns = @('subscriptionid'); Link = '' }
}

# Rows that hang off an allowed fixture-wall post and would be cascade-deleted with it.
$script:PostDependents = @(
    @{ Table = 'postcomment'; EntitySet = 'postcomments'; Id = 'postcommentid'; Attribute = 'postid' }
    @{ Table = 'postlike'; EntitySet = 'postlikes'; Id = 'postlikeid'; Attribute = 'postid' }
)

function script:New-ErJoinedReferenceQuery {
    <# FetchXML on the deleted table, inner-joined to a table that cannot be queried directly. #>
    param([string] $Table, [object] $Definition, [object] $Probe, [object] $ReferencingDefinition, [string[]] $Ids)
    $join = $script:JoinedSystemTables[$Probe.Entity]
    $values = ($Ids | ForEach-Object { "<value>$_</value>" }) -join ''
    $attributes = (@($ReferencingDefinition.PrimaryIdAttribute) + $join.Columns | Select-Object -Unique | ForEach-Object { "<attribute name=`"$_`" />" }) -join ''
    $fetch = "<fetch count=`"5000`"><entity name=`"$Table`"><attribute name=`"$($Definition.PrimaryIdAttribute)`" />" +
        "<filter><condition attribute=`"$($Definition.PrimaryIdAttribute)`" operator=`"in`">$values</condition></filter>" +
        "<link-entity name=`"$($Probe.Entity)`" from=`"$($Probe.Attribute)`" to=`"$($Definition.PrimaryIdAttribute)`" link-type=`"inner`" alias=`"ref`">$attributes$($join.Link)</link-entity></entity></fetch>"
    [pscustomobject]@{
        Table = $Table; Probe = $Probe; Definition = $ReferencingDefinition; IdProperty = $ReferencingDefinition.PrimaryIdAttribute; Joined = $true
        Uri = "$($Definition.EntitySetName)?fetchXml=$([uri]::EscapeDataString($fetch))"
    }
}

function script:ConvertFrom-ErJoinedRow([object] $Row) {
    <# Joined columns arrive as ref.<column>; they are renamed so rules see the referencing table's own columns. #>
    $result = [ordered]@{}
    foreach ($property in $Row.PSObject.Properties) {
        if ($property.Name.Contains('@')) { continue }
        if ($property.Name.StartsWith('ref.')) { $result[$property.Name.Substring(4)] = $property.Value }
        elseif ($property.Name.Contains('.')) { $result[$property.Name] = $property.Value }
    }
    [pscustomobject]$result
}

function Find-EquipmentRentalForeignReference {
    <#
    .SYNOPSIS
        Finds rows outside the fixture that reference fixture rows the plan would delete. Read-only.
    .DESCRIPTION
        Every 1:N relationship from a table with removals (standard and custom, including system tables such as
        activities and notes) and every N:N relationship it takes part in is queried for references to the removal
        IDs, ChunkSize IDs per query (Read settings). A reference is allowed only when the referencing row is itself
        a fixture row (the plan rewrites or deletes it first), is a fixture N:N pair the plan disassociates, or is a
        system-maintained dependent accepted by $SystemDependents (counted in Allowed). Tables that refuse queries
        are read through a FetchXML join from the deleted table ($JoinedSystemTables), and comments and likes on
        allowed posts are looked up as well. Everything else is reported, and so is every query that fails or
        cannot be read completely: the check fails closed. Nothing is skipped.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Target,
        [Parameter(Mandatory)] $Model,
        [Parameter(Mandatory)] $Plan,
        [Parameter(Mandatory)] $Live,
        [Parameter(Mandatory)] $Settings
    )

    $watch = [Diagnostics.Stopwatch]::StartNew()
    $setting = Get-EquipmentRentalStageSetting -Settings $Settings -Operation Read
    $removalTables = @($Plan.Tables.Values | Where-Object { $_.Removals.Count -gt 0 })
    $findings = [Collections.Generic.List[object]]::new()
    $failures = [Collections.Generic.List[object]]::new()
    $systemAllowed = [ordered]@{}
    if (-not $removalTables) { return [pscustomobject]@{ References = $findings; Failures = $failures; Allowed = $systemAllowed; Queries = 0; Relationships = 0; Ms = 0 } }
    $attributeTypes = @{}
    $removalIds = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($entry in $removalTables) { foreach ($id in $entry.Removals) { [void]$removalIds.Add(([string]$id).ToLowerInvariant()) } }
    $context = [pscustomobject]@{ RemovalIds = $removalIds; UserId = (ConvertTo-ErLowerId $Target.UserId) }
    if (-not $context.UserId) { throw 'The target has no verified user ID; foreign references cannot be classified.' }
    $wallPosts = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)

    $entities = @{}
    foreach ($entity in (Invoke-ErWebApi $Target 'EntityDefinitions?$select=LogicalName,EntitySetName,PrimaryIdAttribute').value) { $entities[$entity.LogicalName] = $entity }
    $disassociate = [Collections.Generic.HashSet[string]]::new([string[]]@($Plan.Disassociate), [StringComparer]::OrdinalIgnoreCase)
    $queries = [Collections.Generic.List[object]]::new()
    $relationshipCount = 0
    foreach ($entry in $removalTables) {
        $ids = @($entry.Removals)
        $oneToMany = (Invoke-ErWebApi $Target "EntityDefinitions(LogicalName='$($entry.Name)')/OneToManyRelationships?`$select=SchemaName,ReferencingEntity,ReferencingAttribute").value
        $manyToMany = (Invoke-ErWebApi $Target "EntityDefinitions(LogicalName='$($entry.Name)')/ManyToManyRelationships?`$select=SchemaName,IntersectEntityName,Entity1LogicalName,Entity1IntersectAttribute,Entity2LogicalName,Entity2IntersectAttribute").value
        $probes = [Collections.Generic.List[object]]::new()
        foreach ($relationship in $oneToMany) {
            $probes.Add([pscustomobject]@{ Relationship = $relationship.SchemaName; Entity = $relationship.ReferencingEntity; Attribute = $relationship.ReferencingAttribute; Select = "_$($relationship.ReferencingAttribute)_value"; Kind = '1:N' })
        }
        foreach ($relationship in $manyToMany) {
            $attributes = @()
            if ($relationship.Entity1LogicalName -eq $entry.Name) { $attributes += $relationship.Entity1IntersectAttribute }
            if ($relationship.Entity2LogicalName -eq $entry.Name -and $relationship.Entity2IntersectAttribute -notin $attributes) { $attributes += $relationship.Entity2IntersectAttribute }
            # Intersect tables of system N:N relationships (listmember, bulkoperationlog) expose their keys as lookups,
            # which the Web API names _<attribute>_value; generated intersect tables expose plain GUID columns.
            $other = foreach ($attribute in @($relationship.Entity1IntersectAttribute, $relationship.Entity2IntersectAttribute)) {
                $key = "$($relationship.IntersectEntityName)|$attribute"
                if (-not $attributeTypes.ContainsKey($key)) {
                    $attributeTypes[$key] = (Invoke-ErWebApi $Target "EntityDefinitions(LogicalName='$($relationship.IntersectEntityName)')/Attributes(LogicalName='$attribute')?`$select=AttributeType").AttributeType
                }
                if ($attributeTypes[$key] -in 'Lookup', 'Customer', 'Owner') { "_$($attribute)_value" } else { $attribute }
            }
            foreach ($attribute in $attributes) {
                $probes.Add([pscustomobject]@{ Relationship = $relationship.SchemaName; Entity = $relationship.IntersectEntityName; Attribute = $attribute; Select = $attribute; Kind = 'N:N'
                        Other = @($other) })
            }
        }
        foreach ($probe in $probes) {
            $relationshipCount++
            $definition = $entities[$probe.Entity]
            if ($script:JoinedSystemTables.ContainsKey($probe.Entity)) {
                if (-not $definition) {
                    $failures.Add([pscustomobject]@{ Table = $entry.Name; Relationship = $probe.Relationship; Message = "Referencing table '$($probe.Entity)' has no metadata; references cannot be checked." })
                    continue
                }
                for ($i = 0; $i -lt $ids.Count; $i += $setting.ChunkSize) {
                    $queries.Add((New-ErJoinedReferenceQuery -Table $entry.Name -Definition $entities[$entry.Name] -Probe $probe -ReferencingDefinition $definition `
                                -Ids @($ids[$i..([Math]::Min($ids.Count, $i + $setting.ChunkSize) - 1)])))
                }
                continue
            }
            if (-not $definition -or -not $definition.EntitySetName) {
                $failures.Add([pscustomobject]@{ Table = $entry.Name; Relationship = $probe.Relationship; Message = "Referencing table '$($probe.Entity)' has no entity set; references cannot be checked." })
                continue
            }
            $columns = @($definition.PrimaryIdAttribute, $probe.Select)
            if ($probe.Kind -eq 'N:N') { $columns = @($definition.PrimaryIdAttribute) + $probe.Other }
            if ($script:SystemDependents.ContainsKey($probe.Entity)) { $columns += $script:SystemDependents[$probe.Entity].Columns }
            for ($i = 0; $i -lt $ids.Count; $i += $setting.ChunkSize) {
                $chunk = ($ids[$i..([Math]::Min($ids.Count, $i + $setting.ChunkSize) - 1)] | ForEach-Object { "'$_'" }) -join ','
                $queries.Add([pscustomobject]@{
                        Table = $entry.Name; Probe = $probe; Definition = $definition; IdProperty = $definition.PrimaryIdAttribute; Joined = $false
                        Uri   = "$($definition.EntitySetName)?`$select=$(($columns | Select-Object -Unique) -join ',')&`$filter=Microsoft.Dynamics.CRM.In(PropertyName='$($probe.Attribute)',PropertyValues=[$chunk])"
                    })
            }
        }
    }

    $errs = [Collections.Generic.List[object]]::new()
    $index = 0
    $answered = [Collections.Generic.HashSet[int]]::new()
    # Rows of one response page; a scriptblock so follow-up pages share the same classification.
    $classify = {
        param($Query, $Page)
        foreach ($raw in $Page.value) {
            $row = if ($Query.Joined) { ConvertFrom-ErJoinedRow $raw } else { $raw }
            $referencingId = ConvertTo-ErLowerId (Get-ErProperty $row $Query.IdProperty)
            $allowed = $false
            if ($Query.Probe.Kind -eq '1:N') {
                $allowed = $Live.Tables.Contains($Query.Probe.Entity) -and $Live.Tables[$Query.Probe.Entity].Rows.ContainsKey($referencingId)
            }
            elseif ($Query.Probe.Entity -eq $Model.Intersect.Name) {
                $allowed = $disassociate.Contains("$($row.($Model.Intersect.Attribute1))|$($row.($Model.Intersect.Attribute2))".ToLowerInvariant())
            }
            if (-not $allowed -and $script:SystemDependents.ContainsKey($Query.Probe.Entity) -and (& $script:SystemDependents[$Query.Probe.Entity].Test $row $context)) {
                $allowed = $true
                $systemAllowed[$Query.Probe.Entity] = 1 + $(if ($systemAllowed.Contains($Query.Probe.Entity)) { $systemAllowed[$Query.Probe.Entity] } else { 0 })
                if ($Query.Probe.Entity -eq 'post') { [void]$wallPosts.Add($referencingId) }
            }
            if (-not $allowed) {
                $findings.Add([pscustomobject]@{ Table = $Query.Table; Relationship = $Query.Probe.Relationship; ReferencingTable = $Query.Probe.Entity; ReferencingId = $referencingId })
            }
        }
    }
    # -AutoPaginate emits bare pages without ContentId (and unordered under MaxDop), so responses could not be matched
    # to their query. Pages of 5000 make follow-up pages rare; they are read sequentially for that query. FetchXML
    # queries ask for 5000 rows; a result with more rows fails the check rather than being read partially.
    $prefer = @{ Prefer = 'odata.maxpagesize=5000' }
    $queries | ForEach-Object {
        $index++
        $request = [ordered]@{ ContentId = [string]$index; Method = 'GET'; Uri = $_.Uri }
        if (-not $_.Joined) { $request.Headers = $prefer }
        $request
    } |
        Invoke-DataverseRequest -MaxDop $setting.MaxDop -Connection $Target.Connection -ErrorVariable +errs -ErrorAction SilentlyContinue |
        ForEach-Object {
            $position = [int]$_.ContentId
            $query = $queries[$position - 1]
            if ($_.Error) { $failures.Add([pscustomobject]@{ Table = $query.Table; Relationship = $query.Probe.Relationship; Message = Format-EquipmentRentalError "$($_.Error)" }); return }
            [void]$answered.Add($position)
            if (-not $_.Content) { return }
            $page = $_.Content | ConvertFrom-Json -Depth 16
            if ($query.Joined) {
                $more = $page.PSObject.Properties['@Microsoft.Dynamics.CRM.morerecords']
                if ($more -and $more.Value) {
                    $failures.Add([pscustomobject]@{ Table = $query.Table; Relationship = $query.Probe.Relationship; Message = 'More than 5000 joined references; they cannot be checked completely.' })
                    return
                }
            }
            while ($page) {
                & $classify $query $page
                $next = $page.PSObject.Properties['@odata.nextLink']
                $page = if ($next -and $next.Value) { Invoke-ErWebApi $Target $next.Value -Headers $prefer } else { $null }
            }
        }
    foreach ($record in $errs) {
        if ($record -isnot [Management.Automation.ErrorRecord]) { continue }
        $relationship = $null
        $exception = $record.Exception
        while ($exception -and -not $relationship) {
            $operation = Get-ErProperty $exception 'Operation'
            $position = 0
            if ($operation -and [int]::TryParse([string](Get-ErProperty $operation 'ContentId'), [ref]$position) -and $position -ge 1 -and $position -le $queries.Count) {
                [void]$answered.Add(-$position)
                $relationship = $queries[$position - 1].Probe.Relationship
            }
            $exception = $exception.InnerException
        }
        $failures.Add([pscustomobject]@{ Table = $null; Relationship = $relationship; Message = Format-EquipmentRentalError $record.Exception.Message })
    }
    for ($position = 1; $position -le $queries.Count; $position++) {
        if (-not $answered.Contains($position) -and -not $answered.Contains(-$position)) {
            $failures.Add([pscustomobject]@{ Table = $queries[$position - 1].Table; Relationship = $queries[$position - 1].Probe.Relationship; Message = 'No response.' })
        }
    }
    # Comments and likes on allowed wall posts are user data that would be cascade-deleted with the post.
    $postIds = @($wallPosts)
    $dependentQueries = 0
    foreach ($dependent in $script:PostDependents) {
        for ($i = 0; $i -lt $postIds.Count; $i += $setting.ChunkSize) {
            $chunk = ($postIds[$i..([Math]::Min($postIds.Count, $i + $setting.ChunkSize) - 1)] | ForEach-Object { "'$_'" }) -join ','
            $dependentQueries++
            try {
                $page = Invoke-ErWebApi $Target "$($dependent.EntitySet)?`$select=$($dependent.Id),_$($dependent.Attribute)_value&`$filter=Microsoft.Dynamics.CRM.In(PropertyName='$($dependent.Attribute)',PropertyValues=[$chunk])" -Headers $prefer
                while ($page) {
                    foreach ($row in $page.value) {
                        $findings.Add([pscustomobject]@{ Table = 'post'; Relationship = "$($dependent.Table) on a fixture-wall post"; ReferencingTable = $dependent.Table; ReferencingId = ConvertTo-ErLowerId (Get-ErProperty $row $dependent.Id) })
                    }
                    $next = $page.PSObject.Properties['@odata.nextLink']
                    $page = if ($next -and $next.Value) { Invoke-ErWebApi $Target $next.Value -Headers $prefer } else { $null }
                }
            }
            catch {
                $failures.Add([pscustomobject]@{ Table = 'post'; Relationship = $dependent.Table; Message = Format-EquipmentRentalError $_.Exception.Message })
            }
        }
    }
    [pscustomobject]@{ References = $findings; Failures = $failures; Allowed = $systemAllowed; Queries = $queries.Count + $dependentQueries; Relationships = $relationshipCount; Ms = $watch.ElapsedMilliseconds }
}

#endregion

#region Fixture stamp

function Get-EquipmentRentalManifestHash {
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)][string] $Path)
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($Path))).ToLowerInvariant()
}

function New-EquipmentRentalFixtureStamp {
    <#
    .SYNOPSIS
        Builds the stamp value recorded in the xrmt_FixtureStamp environment variable.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Dataset,
        [Parameter(Mandatory)][ValidateSet('incomplete', 'complete', 'removing')][string] $Status,
        [Parameter(Mandatory)][int] $GeneratorVersion,
        [Parameter(Mandatory)][string] $ManifestSha256,
        [string] $SolutionVersion,
        [Parameter(Mandatory)][string] $RunId,
        [Parameter(Mandatory)][string] $Operation,
        [Parameter(Mandatory)][string] $StartedOn,
        [string] $CompletedOn
    )
    [ordered]@{
        schema           = $script:StampFormat
        dataset          = $Dataset
        status           = $Status
        generatorVersion = $GeneratorVersion
        manifestSha256   = $ManifestSha256
        solutionVersion  = $SolutionVersion
        runId            = $RunId
        operation        = $Operation
        startedOn        = $StartedOn
        completedOn      = $CompletedOn
    }
}

function Test-EquipmentRentalFixtureStampCurrent {
    <#
    .SYNOPSIS
        True when a stamp says the expected dataset, generated by the same generator from the same manifest into the
        same solution version, completed successfully.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param([AllowNull()] $Stamp, [Parameter(Mandatory)][Collections.IDictionary] $Expected)
    if ($null -eq $Stamp) { return $false }
    foreach ($name in 'schema', 'dataset', 'generatorVersion', 'manifestSha256', 'solutionVersion') {
        if ("$($Stamp[$name])" -cne "$($Expected[$name])") { return $false }
    }
    $Stamp['status'] -ceq 'complete'
}

function Get-EquipmentRentalFixtureStamp {
    <#
    .SYNOPSIS
        Reads the xrmt_FixtureStamp definition and its current value (Value is $null when there is none).
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Target)
    $definitions = @((Invoke-ErWebApi $Target "environmentvariabledefinitions?`$select=environmentvariabledefinitionid,schemaname&`$filter=schemaname eq '$script:StampSchemaName'&`$expand=environmentvariabledefinition_environmentvariablevalue(`$select=environmentvariablevalueid,value)").value)
    if ($definitions.Count -ne 1) { throw "Environment variable definition '$script:StampSchemaName' was not found; deploy the EquipmentRental solution first." }
    $values = @($definitions[0].environmentvariabledefinition_environmentvariablevalue)
    if ($values.Count -gt 1) { throw "Environment variable '$script:StampSchemaName' has $($values.Count) values; expected at most one." }
    $value = if ($values.Count) { $values[0] } else { $null }
    $parsed = $null
    if ($value -and $value.value) {
        try { $parsed = ConvertFrom-EquipmentRentalJson $value.value } catch { $parsed = [ordered]@{ status = 'unreadable' } }
    }
    [pscustomobject]@{
        DefinitionId = [guid]$definitions[0].environmentvariabledefinitionid
        ValueId      = if ($value) { [guid]$value.environmentvariablevalueid } else { $null }
        Value        = $parsed
    }
}

function Set-EquipmentRentalFixtureStamp {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)] $Target, [Parameter(Mandatory)] $Current, [Parameter(Mandatory)][Collections.IDictionary] $Stamp)
    $valueId = if ($Current.ValueId) { $Current.ValueId } else { New-EquipmentRentalId 'environmentvariablevalue' $script:StampSchemaName }
    if (-not $PSCmdlet.ShouldProcess($script:StampSchemaName, "Set fixture stamp '$($Stamp.status)'")) { return }
    Invoke-ErWebApi $Target "environmentvariablevalues($valueId)" -Method PATCH -Body ([ordered]@{
            schemaname                                = $script:StampSchemaName
            value                                     = ConvertTo-Json -InputObject $Stamp -Compress
            'EnvironmentVariableDefinitionId@odata.bind' = "/environmentvariabledefinitions($($Current.DefinitionId))"
        }) | Out-Null
}

function Remove-EquipmentRentalFixtureStamp {
    [CmdletBinding(SupportsShouldProcess)]
    param([Parameter(Mandatory)] $Target, [Parameter(Mandatory)] $Current)
    if (-not $Current.ValueId) { return }
    if ($PSCmdlet.ShouldProcess($script:StampSchemaName, 'Remove fixture stamp')) {
        Invoke-ErWebApi $Target "environmentvariablevalues($($Current.ValueId))" -Method DELETE | Out-Null
    }
}

#endregion

#region Verification

function Test-EquipmentRentalFixture {
    <#
    .SYNOPSIS
        Lists every way the live fixture differs from the dataset: conflicts, pending writes, createdon drift and
        manifest differences (row counts and aggregates, compared both ways). An empty result means verified.
        Without -Manifest, the expectation is that no fixture rows or pairs remain (after cleanup).
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param([Parameter(Mandatory)] $Plan, [Parameter(Mandatory)] $Live, [Collections.IDictionary] $Manifest)

    foreach ($conflict in $Live.Conflicts) { "conflict: $($conflict.Table) $($conflict.Id) has key '$($conflict.Key)', which is not the fixture key" }
    foreach ($entry in Format-EquipmentRentalPlan $Plan) {
        $pending = @('Create', 'Update', 'State', 'Deferred', 'Clear', 'Remove' | Where-Object { $entry.$_ } | ForEach-Object { "$_ $($entry.$_)" })
        if ($pending) { "pending: $($entry.Table) $($pending -join ', ')" }
        if ($entry.Drift) { "drift: $($entry.Table) $($entry.Drift) row(s) have a createdon that differs from overriddencreatedon" }
    }
    if ($Manifest) { Compare-EquipmentRentalManifest -Manifest $Manifest -Live $Live.Aggregates }
    else {
        foreach ($table in $Live.Tables.Values) { if ($table.Rows.Count) { "remaining: $($table.Name) $($table.Rows.Count) fixture row(s)" } }
        if ($Live.Pairs.Count) { "remaining: xrmt_equipment_tag $($Live.Pairs.Count) fixture pair(s)" }
    }
}

#endregion

#region Session and stage runner

function Initialize-EquipmentRentalProvisioning {
    <#
    .SYNOPSIS
        Selects PSDataverse explicitly, verifies the target, publisher, solution and stamp definition, and builds the
        model with navigation properties read from the target. Read-only.
    #>
    [CmdletBinding()]
    param(
        [string] $PSDataverseModulePath,
        [switch] $UseInstalledPSDataverse,
        [string] $SettingsPath,
        [string] $EnvironmentUrl,
        [Nullable[guid]] $OrganizationId,
        [object] $Connection
    )

    $settings = Get-EquipmentRentalProvisioningSettings -Path $SettingsPath
    $psDataverse = Import-EquipmentRentalPSDataverse -ModulePath $PSDataverseModulePath -UseInstalled:$UseInstalledPSDataverse -Require (Get-EquipmentRentalRequiredCapability $settings)
    $parameters = @{ EnvironmentUrl = $EnvironmentUrl; Connection = $Connection }
    if ($null -ne $OrganizationId) { $parameters.OrganizationId = $OrganizationId }
    $target = Connect-EquipmentRentalTarget @parameters
    [void](Assert-EquipmentRentalPublisher $target)
    $solution = Get-EquipmentRentalSolution $target
    if (-not $solution) { throw "Solution EquipmentRental is not installed in $($target.Url). Run Deploy-EquipmentRentalSolution.ps1 first." }
    $stamp = Get-EquipmentRentalFixtureStamp $target
    $intersect = Invoke-ErWebApi $target "EntityDefinitions(LogicalName='xrmt_equipment_tag')?`$select=EntitySetName"
    $model = Get-EquipmentRentalProvisioningModel -Navigation (Resolve-EquipmentRentalNavigation $target) -IntersectEntitySet $intersect.EntitySetName
    [pscustomobject]@{
        Target          = $target
        Settings        = $settings
        PSDataverse     = $psDataverse
        Model           = $model
        SolutionVersion = [string]$solution.version
        Stamp           = $stamp
    }
}

function Invoke-EquipmentRentalStagePlan {
    <#
    .SYNOPSIS
        Runs the stages in order and stops at the first stage with a failed item. Returns the stage results.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Session,
        [Parameter(Mandatory)] $Plan,
        [AllowEmptyString()][AllowNull()][string] $DatasetDirectory
    )
    foreach ($stage in Get-EquipmentRentalStage $Plan) {
        $setting = Get-EquipmentRentalStageSetting -Settings $Session.Settings -Table $stage.Table -Operation $stage.Operation
        # Progress goes to the information stream, so callers (and the lifecycle harness) can follow stage starts.
        Write-Information ("  > {0} ({1} item(s), {2}, chunk {3}, dop {4})" -f $stage.Name, $stage.Count, $setting.Transport, $setting.ChunkSize, $setting.MaxDop) -InformationAction Continue
        $result = Invoke-EquipmentRentalWriteStage -Target $Session.Target -Model $Session.Model -Plan $Plan -Stage $stage -Settings $Session.Settings -DatasetDirectory $DatasetDirectory -Confirm:$false
        Write-Information ("    {0} succeeded, {1} rejected, {2} ambiguous, {3} not found in {4:N0} ms ({5} rows/s)" -f $result.Succeeded, $result.Rejected, $result.Ambiguous, $result.NotFound, $result.Ms, $result.RowsPerSecond) -InformationAction Continue
        foreach ($failure in $result.Errors | Select-Object -First 5) {
            Write-Information "    ! $($failure.Kind) $($failure.Id): $($failure.Message)" -InformationAction Continue
        }
        $result
        if ($result.Failed) { break }
    }
}

#endregion

Export-ModuleMember -Function Get-EquipmentRentalProvisioningSettings, Get-EquipmentRentalStageSetting, Get-EquipmentRentalRequiredCapability,
Resolve-EquipmentRentalNavigation, Get-EquipmentRentalProvisioningModel, ConvertFrom-EquipmentRentalJson, ConvertTo-EquipmentRentalRowState,
Get-EquipmentRentalDatasetIndex, Compare-EquipmentRentalManifest, New-EquipmentRentalLiveState, Get-EquipmentRentalLiveState, New-EquipmentRentalProvisioningPlan,
Format-EquipmentRentalPlan, Get-EquipmentRentalStage, New-EquipmentRentalUpsertBody, Get-EquipmentRentalStageItem,
Get-EquipmentRentalFailureKind, Format-EquipmentRentalError, Get-EquipmentRentalFailedId, Invoke-EquipmentRentalWriteStage,
Find-EquipmentRentalForeignReference, Get-EquipmentRentalManifestHash, New-EquipmentRentalFixtureStamp,
Test-EquipmentRentalFixtureStampCurrent, Get-EquipmentRentalFixtureStamp, Set-EquipmentRentalFixtureStamp,
Remove-EquipmentRentalFixtureStamp, Test-EquipmentRentalFixture, Initialize-EquipmentRentalProvisioning, Invoke-EquipmentRentalStagePlan

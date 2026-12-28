#Requires -Version 7.5
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.5.0' }
<#
    Offline tests for the Equipment Rental data generator. No Dataverse connectivity or credentials are used.

        Invoke-Pester ./samples/EquipmentRental/tests

    Minimal, Demo and Standard are generated and checked by default. Large (about 400,000 rows) is checked by
    tests/Measure-EquipmentRentalData.ps1, which also records generation time and peak memory.
#>

BeforeDiscovery {
    $script:ContentDatasets = @('minimal', 'demo', 'standard')
}

BeforeAll {
    $script:Sample = Split-Path -Parent $PSScriptRoot
    Import-Module (Join-Path $Sample 'scripts\EquipmentRental.Data.psm1') -Force
    $script:Config = Get-EquipmentRentalConfiguration
    $script:WorkRoot = Join-Path ([IO.Path]::GetTempPath()) ('equipment-rental-tests-' + [guid]::NewGuid().ToString('N'))
    $script:AsOf = $Config.AsOf
    $script:Manifests = @{}
    foreach ($dataset in 'minimal', 'demo', 'standard') {
        $Manifests[$dataset] = New-EquipmentRentalDataset -Dataset $dataset -OutputDirectory (Join-Path $WorkRoot $dataset)
    }
    $script:RowCache = @{}

    function script:Get-Rows([string] $Dataset, [string] $Table) {
        $key = "$Dataset/$Table"
        if (-not $RowCache.ContainsKey($key)) {
            $rows = [Collections.Generic.List[object]]::new()
            foreach ($line in [IO.File]::ReadLines((Join-Path $WorkRoot $Dataset "$Table.ndjson"))) {
                $rows.Add(($line | ConvertFrom-Json -AsHashtable -DateKind String))
            }
            $RowCache[$key] = $rows
        }
        , $RowCache[$key]
    }

    function script:Get-UtcDate([string] $Value) {
        [datetime]::ParseExact($Value, "yyyy-MM-dd'T'HH:mm:ss'Z'", [cultureinfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal)
    }

    function script:Get-Money([object] $Value) {
        [decimal]::Parse(([double]$Value).ToString('R', [cultureinfo]::InvariantCulture), [Globalization.NumberStyles]::Float, [cultureinfo]::InvariantCulture)
    }

    function script:Get-FileHashes([string] $Directory) {
        $hashes = [ordered]@{}
        foreach ($file in Get-ChildItem -LiteralPath $Directory -File | Sort-Object Name) {
            $hashes[$file.Name] = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
        }
        $hashes
    }

    function script:ConvertTo-Canonical([object] $Value) { $Value | ConvertTo-Json -Depth 10 -Compress }

    function script:Copy-DataDirectory {
        $target = Join-Path $WorkRoot ('data-' + [guid]::NewGuid().ToString('N'))
        Copy-Item -Recurse -LiteralPath (Join-Path $Sample 'data') -Destination $target
        $target
    }

    $script:KeyColumns = @{
        xrmt_equipmentcategory = 'xrmt_code'; xrmt_location = 'xrmt_code'; xrmt_tag = 'xrmt_name'; account = 'accountnumber'
        contact = 'emailaddress1'; xrmt_equipment = 'xrmt_assettag'; xrmt_rental = 'xrmt_rentalnumber'; xrmt_rentalline = 'xrmt_name'
    }
    $script:IdColumns = @{
        xrmt_equipmentcategory = 'xrmt_equipmentcategoryid'; xrmt_location = 'xrmt_locationid'; xrmt_tag = 'xrmt_tagid'; account = 'accountid'
        contact = 'contactid'; xrmt_equipment = 'xrmt_equipmentid'; xrmt_rental = 'xrmt_rentalid'; xrmt_rentalline = 'xrmt_rentallineid'
    }
}

AfterAll {
    Remove-Item -LiteralPath $WorkRoot -Recurse -Force -ErrorAction SilentlyContinue
}

Describe 'Deterministic identifiers' {
    It 'implements RFC 9562 UUIDv5 (reference vector from the RFC namespace for DNS)' {
        InModuleScope EquipmentRental.Data {
            $dns = [ErId]::ToBigEndian([guid]'6ba7b810-9dad-11d1-80b4-00c04fd430c8')
            [ErId]::Create($dns, 'www.example.com') | Should -Be ([guid]'2ed6657d-e927-568b-95e1-2665a8aea6a2')
        }
    }

    It 'derives the sample namespace from its documented URL' {
        InModuleScope EquipmentRental.Data { $script:Namespace | Should -Be ([guid]'50f1ba4f-830b-5a99-bb7a-185f516b0558') }
    }

    It 'matches an independent implementation (Python uuid.uuid5)' {
        New-EquipmentRentalId xrmt_rental R-000001 | Should -Be ([guid]'a8a2a7b2-21ea-5b5a-bab9-a7731d0d813c')
    }

    It 'is case-sensitive, so case-only key variants never share an ID' {
        New-EquipmentRentalId xrmt_tag Hydraulic | Should -Not -Be (New-EquipmentRentalId xrmt_tag hydraulic)
    }

    It 'produces a stable random stream' {
        InModuleScope EquipmentRental.Data {
            $first = [ErRandom]::new('seed', 'stream')
            $second = [ErRandom]::new('seed', 'stream')
            $a = 1..20 | ForEach-Object { $first.NextUInt32() }
            $b = 1..20 | ForEach-Object { $second.NextUInt32() }
            $a | Should -Be $b
            [ErRandom]::new('seed', 'other').NextUInt32() | Should -Not -Be $a[0]
        }
    }
}

Describe 'Generation determinism' {
    It 'regenerates byte-identical files' {
        $again = Join-Path $WorkRoot 'minimal-again'
        New-EquipmentRentalDataset -Dataset minimal -OutputDirectory $again | Out-Null
        ConvertTo-Canonical (Get-FileHashes $again) | Should -Be (ConvertTo-Canonical (Get-FileHashes (Join-Path $WorkRoot 'minimal')))
    }

    It 'does not depend on the current culture' {
        $culture = [cultureinfo]::CurrentCulture
        try {
            [cultureinfo]::CurrentCulture = [cultureinfo]::GetCultureInfo('de-DE')
            $localized = Join-Path $WorkRoot 'minimal-de'
            New-EquipmentRentalDataset -Dataset minimal -OutputDirectory $localized | Out-Null
        }
        finally { [cultureinfo]::CurrentCulture = $culture }
        ConvertTo-Canonical (Get-FileHashes $localized) | Should -Be (ConvertTo-Canonical (Get-FileHashes (Join-Path $WorkRoot 'minimal')))
    }

    It 'matches the committed <_> manifest' -ForEach $ContentDatasets {
        $committed = Get-Content -Raw -LiteralPath (Join-Path $Sample "data\manifests\$_.json") | ConvertFrom-Json
        $generated = Get-Content -Raw -LiteralPath (Join-Path $WorkRoot $_ 'manifest.json') | ConvertFrom-Json
        ConvertTo-Canonical $generated | Should -Be (ConvertTo-Canonical $committed)
    }

    It 'writes UTF-8 without a byte order mark and LF line endings' {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $WorkRoot 'minimal' 'xrmt_location.ndjson'))
        $bytes[0] | Should -Be ([byte][char]'{')
        $bytes -contains [byte]13 | Should -BeFalse
    }
}

Describe '<_> dataset content' -ForEach $ContentDatasets {
    # Row-level checks collect every violation and assert once; a per-row Should would dominate the run time.
    BeforeAll {
        $script:Dataset = $_
        $script:Totals = $Config.Datasets[$Dataset]
        $script:Manifest = $Manifests[$Dataset]
        $script:Ids = @{}
        foreach ($table in $IdColumns.Keys) {
            $set = [Collections.Generic.HashSet[string]]::new()
            foreach ($row in (Get-Rows $Dataset $table)) { [void]$set.Add($row[$IdColumns[$table]]) }
            $Ids[$table] = $set
        }
    }

    BeforeEach {
        $script:Problems = [Collections.Generic.List[string]]::new()
    }

    AfterEach {
        # Report the first few violations; any violation fails the test.
        @($Problems | Select-Object -First 10) | Should -BeNullOrEmpty
    }

    It 'has the configured number of rows per table' {
        foreach ($table in $Totals.Keys) { (Get-Rows $Dataset $table).Count | Should -Be $Totals[$table] -Because $table }
        $Manifest.tables['xrmt_rentalline'].rows | Should -Be (Get-Rows $Dataset 'xrmt_rentalline').Count
    }

    It 'derives every primary ID from its natural key and keeps IDs unique' {
        foreach ($table in $IdColumns.Keys) {
            $rows = Get-Rows $Dataset $table
            if ($Ids[$table].Count -ne $rows.Count) { $Problems.Add("$table has duplicate IDs") }
            foreach ($row in $rows) {
                $key = $row[$KeyColumns[$table]]
                if ($row[$IdColumns[$table]] -ne (New-EquipmentRentalId $table $key).ToString()) { $Problems.Add("$table '$key' has a non-derived ID") }
            }
        }
    }

    It 'keeps natural keys unique case-insensitively, like Dataverse alternate keys' {
        foreach ($table in $KeyColumns.Keys) {
            $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            foreach ($row in (Get-Rows $Dataset $table)) { if (-not $seen.Add($row[$KeyColumns[$table]])) { $Problems.Add("$table key '$($row[$KeyColumns[$table]])' is duplicated") } }
        }
        $seen = [Collections.Generic.HashSet[string]]::new()
        foreach ($row in (Get-Rows $Dataset 'xrmt_rentalline')) { if (-not $seen.Add("$($row['_xrmt_rentalid_value'])/$($row['xrmt_linenumber'])")) { $Problems.Add("duplicate line $($row['xrmt_name'])") } }
        $seen = [Collections.Generic.HashSet[string]]::new()
        foreach ($row in (Get-Rows $Dataset 'xrmt_equipment_tag')) { if (-not $seen.Add("$($row['xrmt_equipmentid'])/$($row['xrmt_tagid'])")) { $Problems.Add("duplicate equipment-tag pair $($row['xrmt_equipmentid'])") } }
    }

    It 'resolves every lookup to a row of the right table in the same dataset' {
        $lookups = @(
            @('xrmt_equipmentcategory', '_xrmt_parentcategoryid_value', 'xrmt_equipmentcategory'),
            @('account', '_primarycontactid_value', 'contact'),
            @('xrmt_equipment', '_xrmt_categoryid_value', 'xrmt_equipmentcategory'),
            @('xrmt_equipment', '_xrmt_homelocationid_value', 'xrmt_location'),
            @('xrmt_rental', '_xrmt_sitecontactid_value', 'contact'),
            @('xrmt_rental', '_xrmt_pickuplocationid_value', 'xrmt_location'),
            @('xrmt_rental', '_xrmt_returnlocationid_value', 'xrmt_location'),
            @('xrmt_rentalline', '_xrmt_rentalid_value', 'xrmt_rental'),
            @('xrmt_rentalline', '_xrmt_equipmentid_value', 'xrmt_equipment'),
            @('xrmt_equipment_tag', 'xrmt_equipmentid', 'xrmt_equipment'),
            @('xrmt_equipment_tag', 'xrmt_tagid', 'xrmt_tag'))
        foreach ($lookup in $lookups) {
            foreach ($row in (Get-Rows $Dataset $lookup[0])) {
                $value = $row[$lookup[1]]
                if ($null -ne $value -and -not $Ids[$lookup[2]].Contains($value)) { $Problems.Add("$($lookup[0]).$($lookup[1]) -> missing $value") }
            }
        }
        foreach ($polymorphic in @(@('contact', 'parentcustomerid'), @('xrmt_rental', 'xrmt_customerid'))) {
            foreach ($row in (Get-Rows $Dataset $polymorphic[0])) {
                $value = $row["_$($polymorphic[1])_value"]
                $target = $row["_$($polymorphic[1])_value@Microsoft.Dynamics.CRM.lookuplogicalname"]
                if ($null -eq $value) {
                    if ($null -ne $target) { $Problems.Add("$($polymorphic[0]) has an annotation without a value") }
                    if ($polymorphic[0] -eq 'xrmt_rental') { $Problems.Add("rental $($row['xrmt_rentalnumber']) has no customer") }
                    continue
                }
                if ($target -notin 'account', 'contact' -or -not $Ids[$target].Contains($value)) { $Problems.Add("$($polymorphic[0]).$($polymorphic[1]) -> missing $target $value") }
            }
        }
    }

    It 'stores rental totals equal to the sum of calculated line totals' {
        $linesByRental = @{}
        foreach ($line in (Get-Rows $Dataset 'xrmt_rentalline')) {
            $list = $linesByRental[$line['_xrmt_rentalid_value']]
            if ($null -eq $list) { $list = [Collections.Generic.List[object]]::new(); $linesByRental[$line['_xrmt_rentalid_value']] = $list }
            $list.Add($line)
        }
        $grand = [decimal]0
        $quantity = 0L
        $dayTotal = 0L
        foreach ($rental in (Get-Rows $Dataset 'xrmt_rental')) {
            # xrmt_days = DIFFINDAYS(pickup, due); xrmt_linetotal = quantity * daily rate * days.
            $days = ((Get-UtcDate $rental['xrmt_dueon']).Date - (Get-UtcDate $rental['xrmt_pickupon']).Date).Days
            if ($days -lt 0) { $Problems.Add("$($rental['xrmt_rentalnumber']) has negative days") }
            $total = [decimal]0
            $lines = $linesByRental[$rental['xrmt_rentalid']]
            if ($null -ne $lines) {
                foreach ($line in $lines) {
                    $total += [decimal]$line['xrmt_quantity'] * (Get-Money $line['xrmt_dailyrate']) * $days
                    $quantity += $line['xrmt_quantity']
                    $dayTotal += $days
                }
            }
            if ((Get-Money $rental['xrmt_totalamount']) -ne $total) { $Problems.Add("$($rental['xrmt_rentalnumber']) total $($rental['xrmt_totalamount']) <> $total") }
            $grand += $total
        }
        $Manifest.aggregates.xrmt_rental.totalAmount | Should -Be $grand.ToString('0.00', [cultureinfo]::InvariantCulture)
        $Manifest.aggregates.xrmt_rentalline.lineTotal | Should -Be $grand.ToString('0.00', [cultureinfo]::InvariantCulture)
        $Manifest.aggregates.xrmt_rentalline.quantity | Should -Be $quantity.ToString()
        $Manifest.aggregates.xrmt_rentalline.days | Should -Be $dayTotal.ToString()
    }

    It 'keeps rental dates and statuses consistent with the as-of instant' {
        $statusFor = @{ '0/1' = 'Draft'; '0/128810000' = 'Reserved'; '0/128810001' = 'On rent'; '1/2' = 'Returned'; '1/128810002' = 'Cancelled' }
        $counts = @{}
        foreach ($rental in (Get-Rows $Dataset 'xrmt_rental')) {
            $number = $rental['xrmt_rentalnumber']
            $pickup = Get-UtcDate $rental['xrmt_pickupon']
            $due = Get-UtcDate $rental['xrmt_dueon']
            $returned = if ($null -ne $rental['xrmt_returnedon']) { Get-UtcDate $rental['xrmt_returnedon'] } else { $null }
            $label = $statusFor["$($rental['statecode'])/$($rental['statuscode'])"]
            if (-not $label) { $Problems.Add("$number has an invalid state/status"); continue }
            $counts[$label]++
            # The 10:00-11:59 UTC window keeps DIFFINDAYS identical in every UTC offset.
            if ($pickup.Hour -notin 10, 11 -or $due.Hour -notin 10, 11) { $Problems.Add("$number pickup or due is outside 10:00-11:59 UTC") }
            if ($due -lt $pickup) { $Problems.Add("$number is due before pickup") }
            if ((Get-UtcDate $rental['overriddencreatedon']) -gt $AsOf) { $Problems.Add("$number was created after the as-of instant") }
            $valid = switch ($label) {
                'Returned' { $null -ne $returned -and $returned -gt $pickup -and $returned -le $AsOf -and $due -le $AsOf }
                'Cancelled' { $null -eq $returned -and $due -le $AsOf }
                'On rent' { $null -eq $returned -and $pickup -le $AsOf -and $due -gt $AsOf }
                default { $null -eq $returned -and $pickup -gt $AsOf }
            }
            if (-not $valid) { $Problems.Add("$number dates are inconsistent with status $label") }
        }
        foreach ($label in $counts.Keys) { $Manifest.aggregates.xrmt_rental.byStatus[$label] | Should -Be $counts[$label] -Because $label }
    }

    It 'records return conditions only for returned rentals' {
        $returned = [Collections.Generic.HashSet[string]]::new()
        foreach ($rental in (Get-Rows $Dataset 'xrmt_rental')) { if ($rental['statecode'] -eq 1 -and $rental['statuscode'] -eq 2) { [void]$returned.Add($rental['xrmt_rentalid']) } }
        foreach ($line in (Get-Rows $Dataset 'xrmt_rentalline')) {
            if (($null -ne $line['xrmt_returncondition']) -ne $returned.Contains($line['_xrmt_rentalid_value'])) { $Problems.Add("$($line['xrmt_name']) return condition does not match the rental status") }
        }
    }

    It 'uses only defined choice, multi-select and status values' {
        $conditions = 128810000, 128810001, 128810002, 128810003, 128810009
        $requirements = 128810000, 128810001, 128810002, 128810003
        $channels = 128810000, 128810001, 128810002, 128810003
        foreach ($row in (Get-Rows $Dataset 'xrmt_equipment')) {
            $tag = $row['xrmt_assettag']
            if ($row['xrmt_condition'] -notin $conditions) { $Problems.Add("$tag condition") }
            if ("$($row['statecode'])/$($row['statuscode'])" -notin '0/1', '0/128810000', '0/128810001', '1/2') { $Problems.Add("$tag status") }
            if ($null -ne $row['xrmt_requirements']) {
                $values = @($row['xrmt_requirements'].Split(',') | ForEach-Object { [int]$_ })
                if (@($values | Where-Object { $_ -notin $requirements }).Count -gt 0) { $Problems.Add("$tag requirements") }
                if ((($values | Sort-Object -Unique) -join ',') -ne $row['xrmt_requirements']) { $Problems.Add("$tag requirements are not sorted and distinct") }
            }
        }
        foreach ($row in (Get-Rows $Dataset 'xrmt_location')) { if ($row['xrmt_locationtype'] -notin 128810000, 128810001, 128810005) { $Problems.Add("$($row['xrmt_code']) type") } }
        foreach ($row in (Get-Rows $Dataset 'xrmt_rentalline')) { if ($null -ne $row['xrmt_returncondition'] -and $row['xrmt_returncondition'] -notin $conditions) { $Problems.Add("$($row['xrmt_name']) condition") } }
        foreach ($row in (Get-Rows $Dataset 'xrmt_rental')) { if ($null -ne $row['xrmt_channel'] -and $row['xrmt_channel'] -notin $channels) { $Problems.Add("$($row['xrmt_rentalnumber']) channel") } }
        foreach ($table in 'account', 'contact', 'xrmt_location', 'xrmt_tag', 'xrmt_equipmentcategory', 'xrmt_rentalline') {
            foreach ($row in (Get-Rows $Dataset $table)) { if ("$($row['statecode'])/$($row['statuscode'])" -notin '0/1', '1/2') { $Problems.Add("$table $($row[$KeyColumns[$table]]) status") } }
        }
    }

    It 'closes the account and primary contact cycle consistently' {
        $contacts = @{}
        foreach ($contact in (Get-Rows $Dataset 'contact')) { $contacts[$contact['contactid']] = $contact }
        foreach ($account in (Get-Rows $Dataset 'account')) {
            $primary = $account['_primarycontactid_value']
            if ($null -ne $primary -and $contacts[$primary]['_parentcustomerid_value'] -ne $account['accountid']) { $Problems.Add("$($account['accountnumber']) primary contact belongs elsewhere") }
        }
    }

    It 'keeps the category hierarchy acyclic, at most three levels deep, and core leaves childless' {
        $parents = @{}
        foreach ($row in (Get-Rows $Dataset 'xrmt_equipmentcategory')) { $parents[$row['xrmt_equipmentcategoryid']] = $row['_xrmt_parentcategoryid_value'] }
        foreach ($id in $parents.Keys) {
            $depth = 1; $current = $id
            while ($null -ne $parents[$current] -and $depth -le 3) { $depth++; $current = $parents[$current] }
            if ($depth -gt 3) { $Problems.Add("category $id is deeper than three levels or cyclic") }
        }
        foreach ($leaf in 'CAT-EARTH-EXC-MINI', 'CAT-EARTH-DRILL', 'CAT-ACCESS-LIFT', 'CAT-TOOLS-DRILL') {
            $leafId = (New-EquipmentRentalId xrmt_equipmentcategory $leaf).ToString()
            if ($parents.Values -contains $leafId) { $Problems.Add("$leaf has children") }
        }
    }

    It 'never references isolated core records' {
        $dormant = (New-EquipmentRentalId account ER-A-DORMANT).ToString()
        $unused = (New-EquipmentRentalId contact unused.contact@equipmentrental.example).ToString()
        $isolated = @{
            '_xrmt_homelocationid_value'   = @((New-EquipmentRentalId xrmt_location LOC-DXB).ToString())
            '_xrmt_pickuplocationid_value' = @((New-EquipmentRentalId xrmt_location LOC-DXB).ToString())
            '_xrmt_returnlocationid_value' = @((New-EquipmentRentalId xrmt_location LOC-DXB).ToString())
            '_xrmt_equipmentid_value'      = @((New-EquipmentRentalId xrmt_equipment EQ-NEVER).ToString())
            '_xrmt_customerid_value'       = @($dormant, $unused)
            '_parentcustomerid_value'      = @($dormant, $unused)
            '_primarycontactid_value'      = @($unused)
            '_xrmt_sitecontactid_value'    = @($unused)
        }
        foreach ($table in 'xrmt_equipment', 'xrmt_rental', 'xrmt_rentalline', 'contact', 'account') {
            foreach ($row in (Get-Rows $Dataset $table)) {
                foreach ($column in $isolated.Keys) {
                    if ($row.ContainsKey($column) -and $row[$column] -in $isolated[$column]) { $Problems.Add("$table.$column references an isolated record") }
                }
            }
        }
        $never = (New-EquipmentRentalId xrmt_equipment EQ-NEVER).ToString()
        foreach ($row in (Get-Rows $Dataset 'xrmt_equipment_tag')) { if ($row['xrmt_equipmentid'] -eq $never) { $Problems.Add('EQ-NEVER is tagged by generated data') } }
    }

    It 'uses only reserved example domains for email addresses and websites' {
        foreach ($table in 'account', 'contact', 'xrmt_location') {
            foreach ($row in (Get-Rows $Dataset $table)) {
                foreach ($column in 'emailaddress1', 'xrmt_email') {
                    if ($row.ContainsKey($column) -and $null -ne $row[$column] -and $row[$column] -notmatch '@([a-z0-9-]+\.)*equipmentrental\.example$') { $Problems.Add("$table.$column $($row[$column])") }
                }
                if ($row.ContainsKey('xrmt_website') -and $null -ne $row['xrmt_website'] -and $row['xrmt_website'] -notmatch '^https://equipmentrental\.example/') { $Problems.Add("website $($row['xrmt_website'])") }
            }
        }
    }

    It 'contains every curated edge case' {
        $equipment = @{}; foreach ($row in (Get-Rows $Dataset 'xrmt_equipment')) { $equipment[$row['xrmt_assettag']] = $row }
        $rentals = @{}; foreach ($row in (Get-Rows $Dataset 'xrmt_rental')) { $rentals[$row['xrmt_rentalnumber']] = $row }
        $equipment['EQ-MAXLEN']['xrmt_name'].Length | Should -Be 200
        $equipment['EQ-SPACE']['xrmt_name'] | Should -BeExactly '  Generator 5 kVA  '
        $equipment["O'Brien-01"]['xrmt_name'] | Should -BeExactly 'Pump 🚰 (O''Brien)'
        $equipment['EQ-MINI-01']['xrmt_purchasedate'] | Should -Be '2024-02-29'
        $equipment['EQ-MINI-01']['xrmt_requirements'] | Should -Be '128810000,128810001,128810002,128810003'
        $equipment['EQ-DRILL-01']['xrmt_requirements'] | Should -Be '128810002'
        $equipment['EQ-LIFT-01']['xrmt_requirements'] | Should -BeNullOrEmpty
        $equipment['EQ-RETIRED']['xrmt_condition'] | Should -Be 128810009
        (Get-Money $equipment['EQ-DRILL-01']['xrmt_purchaseprice']) | Should -Be 0
        $rentals['R-C005']['statuscode'] | Should -Be 1
        (Get-Rows $Dataset 'xrmt_rentalline') | Where-Object { $_['_xrmt_rentalid_value'] -eq $rentals['R-C005']['xrmt_rentalid'] } | Should -BeNullOrEmpty
        (Get-Money $rentals['R-C009']['xrmt_totalamount']) | Should -Be 0
        $rentals['R-C001']['_xrmt_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'] | Should -Be 'account'
        $rentals['R-C002']['_xrmt_customerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'] | Should -Be 'contact'
        $rentals['R-C011']['xrmt_notes'] | Should -Match "`n"
        (Get-Rows $Dataset 'contact') | Where-Object { $_['_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'] -eq 'contact' } | Should -Not -BeNullOrEmpty
        (Get-Rows $Dataset 'xrmt_location') | Where-Object { [double]$_['xrmt_longitude'] -lt 0 } | Should -Not -BeNullOrEmpty
        foreach ($label in 'Draft', 'Reserved', 'On rent', 'Returned', 'Cancelled') { $Manifest.aggregates.xrmt_rental.byStatus[$label] | Should -BeGreaterThan 0 -Because $label }
        foreach ($label in 'Available', 'On rent', 'In maintenance', 'Retired') { $Manifest.aggregates.xrmt_equipment.byStatus[$label] | Should -BeGreaterThan 0 -Because $label }
    }
}

Describe 'Dataset transitions' {
    It 'shrinks Demo to Minimal by removing exactly the rows Minimal does not contain' {
        $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot 'demo') -To (Join-Path $WorkRoot 'minimal') -IncludeIds
        foreach ($entry in $plan.Tables.Values) {
            $entry.Retained + $entry.Removed | Should -Be (Get-Rows demo $entry.Table).Count -Because $entry.Table
            # Equipment-tag pairs depend on the tag pool size, so they are reconciled rather than nested.
            if ($entry.Table -eq 'xrmt_equipment_tag') { continue }
            $entry.Added | Should -Be 0 -Because "$($entry.Table): Minimal is contained in Demo"
            $entry.Retained | Should -Be $entry.Target -Because $entry.Table
        }
    }

    It 'grows Minimal to Demo without removing entities' {
        $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot 'minimal') -To (Join-Path $WorkRoot 'demo')
        foreach ($entry in $plan.Tables.Values) {
            if ($entry.Table -ne 'xrmt_equipment_tag') { $entry.Removed | Should -Be 0 -Because "generated keys of $($entry.Table) are stable across datasets" }
        }
        $plan.Tables['xrmt_rental'].Added | Should -Be 225
    }

    It 'converges to the target ID set and never removes a row the target references' {
        foreach ($pair in @(@('standard', 'demo'), @('demo', 'minimal'), @('minimal', 'standard'))) {
            $from, $to = $pair
            $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot $from) -To (Join-Path $WorkRoot $to) -IncludeIds
            $removed = [Collections.Generic.HashSet[string]]::new()
            foreach ($entry in $plan.Tables.Values) {
                if ($IdColumns.ContainsKey($entry.Table)) {
                    # (from - removed) + added must equal the target exactly.
                    $state = [Collections.Generic.HashSet[string]]::new()
                    foreach ($row in (Get-Rows $from $entry.Table)) { [void]$state.Add($row[$IdColumns[$entry.Table]]) }
                    foreach ($id in $entry.RemovedIds) { [void]$state.Remove($id) }
                    foreach ($id in $entry.AddedIds) { [void]$state.Add($id) }
                    $target = @((Get-Rows $to $entry.Table) | ForEach-Object { $_[$IdColumns[$entry.Table]] })
                    $state.SetEquals([string[]]$target) | Should -BeTrue -Because "$from -> $to converges for $($entry.Table)"
                    foreach ($id in $entry.RemovedIds) { [void]$removed.Add($id) }
                }
            }
            $problems = [Collections.Generic.List[string]]::new()
            foreach ($table in $IdColumns.Keys) {
                foreach ($row in (Get-Rows $to $table)) {
                    if ($removed.Contains($row[$IdColumns[$table]])) { $problems.Add("$from -> $to removes target $table $($row[$KeyColumns[$table]])") }
                    foreach ($column in $row.Keys) {
                        if ($column -like '_*_value' -and $null -ne $row[$column] -and $removed.Contains($row[$column])) { $problems.Add("$from -> $to removes a row referenced by $table.$column") }
                    }
                }
            }
            @($problems | Select-Object -First 10) | Should -BeNullOrEmpty
        }
    }

    It 'is a no-op when the target is already provisioned' {
        $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot 'demo') -To (Join-Path $WorkRoot 'demo')
        $plan.Tables.Values | ForEach-Object { $_.Added + $_.Removed | Should -Be 0 -Because $_.Table }
        $plan.Steps | Where-Object Phase -EQ 'Remove' | Should -BeNullOrEmpty
    }

    It 'adds everything into an empty environment' {
        $plan = Get-EquipmentRentalTransition -To (Join-Path $WorkRoot 'minimal')
        $plan.Tables.Values | ForEach-Object { $_.Added | Should -Be $_.Target -Because $_.Table; $_.Removed | Should -Be 0 }
    }

    It 'upserts before it removes, and removes children before parents' {
        $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot 'standard') -To (Join-Path $WorkRoot 'minimal')
        $phases = @($plan.Steps.Phase)
        $lastUpsert = [array]::LastIndexOf($phases, 'Upsert')
        $firstRemove = [array]::IndexOf($phases, 'Remove')
        $firstRemove | Should -BeGreaterThan $lastUpsert
        $phases[0] | Should -Be 'Guard'
        $phases[-1] | Should -Be 'Stamp'
        $removeOrder = @($plan.Steps | Where-Object Phase -EQ 'Remove' | ForEach-Object Table)
        $removeOrder | Should -Be @('xrmt_equipment_tag', 'xrmt_rentalline', 'xrmt_rental', 'xrmt_equipment', 'contact', 'account', 'xrmt_tag', 'xrmt_location', 'xrmt_equipmentcategory')
    }

    It 'deletes removed categories leaf first' {
        $plan = Get-EquipmentRentalTransition -From (Join-Path $WorkRoot 'standard') -To (Join-Path $WorkRoot 'minimal')
        $parents = @{}
        foreach ($row in (Get-Rows standard 'xrmt_equipmentcategory')) { $parents[$row['xrmt_equipmentcategoryid']] = $row['_xrmt_parentcategoryid_value'] }
        $order = @($plan.CategoryOrder)
        $order.Count | Should -Be $plan.Tables['xrmt_equipmentcategory'].Removed
        for ($i = 0; $i -lt $order.Count; $i++) {
            $parent = $parents[$order[$i]]
            if ($null -ne $parent -and $order -contains $parent) { [array]::IndexOf($order, $parent) | Should -BeGreaterThan $i }
        }
    }
}

Describe 'Row ownership' {
    It 'recognizes fixture rows by their derived ID' {
        foreach ($row in (Get-Rows minimal 'xrmt_equipment')) {
            Get-EquipmentRentalRowOwnership -Table xrmt_equipment -Id $row['xrmt_equipmentid'] -Key $row['xrmt_assettag'] | Should -Be 'Fixture'
        }
        Get-EquipmentRentalRowOwnership -Table xrmt_rental -Id (New-EquipmentRentalId xrmt_rental R-999999) -Key R-999999 | Should -Be 'Fixture'
    }

    It 'reports a conflict when a foreign row holds a fixture key' {
        $foreign = [guid]::NewGuid()
        Get-EquipmentRentalRowOwnership -Table xrmt_equipmentcategory -Id $foreign -Key CAT-EARTH | Should -Be 'Conflict'
        Get-EquipmentRentalRowOwnership -Table xrmt_equipmentcategory -Id $foreign -Key cat-earth | Should -Be 'Conflict' -Because 'alternate keys are case-insensitive'
        Get-EquipmentRentalRowOwnership -Table xrmt_rental -Id $foreign -Key R-000123 | Should -Be 'Conflict'
        Get-EquipmentRentalRowOwnership -Table xrmt_tag -Id $foreign -Key 'low NOISE' | Should -Be 'Conflict'
        Get-EquipmentRentalRowOwnership -Table contact -Id $foreign -Key c00042@equipmentrental.example | Should -Be 'Conflict'
        Get-EquipmentRentalRowOwnership -Table xrmt_rentalline -Id $foreign -Key R-C001/1 | Should -Be 'Conflict'
    }

    It 'reports a conflict when the row at an expected fixture ID carries another key' {
        $id = New-EquipmentRentalId account ER-A-NORTHWIND
        Get-EquipmentRentalRowOwnership -Table account -Id $id -Key ER-A-SOMETHING-ELSE -ExpectedKey ER-A-NORTHWIND | Should -Be 'Conflict'
        Get-EquipmentRentalRowOwnership -Table account -Id $id -Key ER-A-NORTHWIND -ExpectedKey ER-A-NORTHWIND | Should -Be 'Fixture'
    }

    It 'leaves unrelated rows alone' {
        Get-EquipmentRentalRowOwnership -Table contact -Id ([guid]::NewGuid()) -Key someone@contoso.com | Should -Be 'Foreign'
        Get-EquipmentRentalRowOwnership -Table account -Id ([guid]::NewGuid()) -Key $null | Should -Be 'Foreign'
        Get-EquipmentRentalRowOwnership -Table xrmt_tag -Id ([guid]::NewGuid()) -Key 'Not a fixture tag' | Should -Be 'Foreign'
    }
}

Describe 'Core data validation' {
    It 'rejects <Name>' -ForEach @(
        @{ Name = 'an unknown column'; File = 'xrmt_tag.json'; Find = '"xrmt_color": "#1F6FEB"'; Replace = '"xrmt_colour": "#1F6FEB"'; Error = "*unknown column 'xrmt_colour'*" }
        @{ Name = 'case-only duplicate keys'; File = 'xrmt_tag.json'; Find = '{ "xrmt_name": "Heavy" }'; Replace = '{ "xrmt_name": "hydraulic" }'; Error = '*case-insensitive*' }
        @{ Name = 'an unknown reference'; File = 'xrmt_equipment.json'; Find = '"xrmt_categoryid": "CAT-TOOLS-DRILL"'; Replace = '"xrmt_categoryid": "CAT-MISSING"'; Error = "*unknown xrmt_equipmentcategory 'CAT-MISSING'*" }
        @{ Name = 'a computed column'; File = 'xrmt_rental.json'; Find = '"xrmt_channel": "Walk-in",'; Replace = '"xrmt_channel": "Walk-in", "xrmt_totalamount": 1,'; Error = '*generator computes it*' }
        @{ Name = 'an unknown choice label'; File = 'xrmt_location.json'; Find = '"xrmt_locationtype": "Depot"'; Replace = '"xrmt_locationtype": "Harbour"'; Error = "*unknown locationtype label 'Harbour'*" }
        @{ Name = 'a non-UTC timestamp'; File = 'xrmt_rental.json'; Find = '"2025-03-28T10:30:00Z"'; Replace = '"2025-03-28T10:30:00+01:00"'; Error = '*ISO 8601 UTC timestamp*' }
        @{ Name = 'text longer than the column'; File = 'xrmt_tag.json'; Find = '"#1F6FEB"'; Replace = '"#1F6FEB00"'; Error = '*maximum is 7*' }
    ) {
        $data = Copy-DataDirectory
        $path = Join-Path $data "core\$File"
        $text = [IO.File]::ReadAllText($path)
        $text.Contains($Find) | Should -BeTrue -Because 'the test fixture must apply'
        [IO.File]::WriteAllText($path, $text.Replace($Find, $Replace))
        { New-EquipmentRentalDataset -Dataset minimal -OutputDirectory (Join-Path $data 'out') -DataDirectory $data } | Should -Throw -ExpectedMessage $Error
    }

    It 'rejects datasets smaller than the core data' {
        $data = Copy-DataDirectory
        $path = Join-Path $data 'datasets.json'
        [IO.File]::WriteAllText($path, [IO.File]::ReadAllText($path).Replace('"xrmt_rental": 25', '"xrmt_rental": 5'))
        { New-EquipmentRentalDataset -Dataset minimal -OutputDirectory (Join-Path $data 'out') -DataDirectory $data } | Should -Throw -ExpectedMessage '*core data alone has 12*'
    }
}

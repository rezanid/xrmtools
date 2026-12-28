#Requires -Version 7.5
#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.5.0' }
<#
    Offline tests for Equipment Rental provisioning: settings, PSDataverse selection, payloads, plans, stage order,
    dataset transitions, failure accounting, foreign-reference rules, the fixture stamp and manifest verification.
    No Dataverse connectivity or credentials are used. Live environments are simulated from generated rows in the
    Web API read shape, the same shape the live scan receives.

        Invoke-Pester ./samples/EquipmentRental/tests
#>

BeforeAll {
    $script:Sample = Split-Path -Parent $PSScriptRoot
    Import-Module (Join-Path $Sample 'scripts\EquipmentRental.Data.psm1') -Force
    Import-Module (Join-Path $Sample 'scripts\EquipmentRental.Target.psm1') -Force
    Import-Module (Join-Path $Sample 'scripts\EquipmentRental.Provisioning.psm1') -Force
    $script:WorkRoot = Join-Path ([IO.Path]::GetTempPath()) ('equipment-rental-provisioning-' + [guid]::NewGuid().ToString('N'))
    $script:Minimal = Join-Path $WorkRoot 'minimal'
    $script:Demo = Join-Path $WorkRoot 'demo'
    [void](New-EquipmentRentalDataset -Dataset minimal -OutputDirectory $Minimal)
    [void](New-EquipmentRentalDataset -Dataset demo -OutputDirectory $Demo)
    $script:Model = Get-EquipmentRentalProvisioningModel
    $script:Manifest = Get-Content -Raw (Join-Path $Sample 'data\manifests\minimal.json') | ConvertFrom-EquipmentRentalJson

    function script:Read-Rows([string] $Directory, [string] $Table) {
        $file = if ($Table -eq 'xrmt_equipment_tag') { 'xrmt_equipment_tag.ndjson' } else { $Model.Tables[$Table].File }
        foreach ($line in [IO.File]::ReadLines((Join-Path $Directory $file))) { ConvertFrom-EquipmentRentalJson $line }
    }

    # Turns generated rows into what Dataverse returns: createdon instead of overriddencreatedon, lookup annotations,
    # and the calculated rental line columns.
    function script:ConvertTo-LiveRows([string] $Directory) {
        $rentals = @{}
        foreach ($rental in Read-Rows $Directory 'xrmt_rental') { $rentals[$rental['xrmt_rentalid']] = $rental }
        $rows = @{}
        foreach ($table in $Model.Tables.Values) {
            $rows[$table.Name] = [Collections.Generic.List[object]]::new()
            foreach ($row in Read-Rows $Directory $table.Name) {
                $row['createdon'] = $row['overriddencreatedon']
                $row.Remove('overriddencreatedon')
                foreach ($lookup in $table.Lookups) {
                    $annotation = "$($lookup.Property)@Microsoft.Dynamics.CRM.lookuplogicalname"
                    if ($row[$lookup.Property] -and -not $row[$annotation]) { $row[$annotation] = $lookup.Targets[0] }
                }
                if ($table.Name -eq 'xrmt_rentalline') {
                    $rental = $rentals[$row['_xrmt_rentalid_value']]
                    $days = ([datetime]::Parse($rental['xrmt_dueon'], $null, 'RoundtripKind').Date - [datetime]::Parse($rental['xrmt_pickupon'], $null, 'RoundtripKind').Date).Days
                    $row['xrmt_days'] = [decimal]$days
                    $row['xrmt_linetotal'] = [decimal]$days * $row['xrmt_quantity'] * $row['xrmt_dailyrate']
                }
                $rows[$table.Name].Add($row)
            }
        }
        $rows
    }

    function script:New-Live([hashtable] $Rows, [object[]] $Pairs, $Index) {
        New-EquipmentRentalLiveState -Model $Model -Index $Index -Rows $Rows -Pairs $Pairs
    }

    function script:Find-Row([hashtable] $Rows, [string] $Table, [string] $Key) {
        $keyColumn = $Model.Tables[$Table].Key
        $Rows[$Table] | Where-Object { $_[$keyColumn] -eq $Key } | Select-Object -First 1
    }

    $script:MinimalIndex = Get-EquipmentRentalDatasetIndex -Model $Model -DatasetDirectory $Minimal
    $script:EmptyIndex = Get-EquipmentRentalDatasetIndex -Model $Model -DatasetDirectory $null
    $script:MinimalPairs = @(Read-Rows $Minimal 'xrmt_equipment_tag')

    function script:Get-ConvergedPlan([scriptblock] $Change) {
        $rows = ConvertTo-LiveRows $Minimal
        $pairs = [Collections.Generic.List[object]]::new([object[]](Read-Rows $Minimal 'xrmt_equipment_tag'))
        if ($Change) { & $Change $rows $pairs }
        $live = New-Live $rows $pairs.ToArray() $MinimalIndex
        [pscustomobject]@{ Live = $live; Plan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $Minimal -Live $live -Index $MinimalIndex }
    }
}

AfterAll {
    if ($WorkRoot -and (Test-Path $WorkRoot)) { Remove-Item -Recurse -Force $WorkRoot }
}

Describe 'Settings' {
    It 'defaults to streaming UpsertMultiple for upserts and individual requests for deletes' {
        $settings = Get-EquipmentRentalProvisioningSettings
        $upsert = Get-EquipmentRentalStageSetting -Settings $settings -Table xrmt_rental -Operation Upsert
        $upsert.Transport | Should -Be 'UpsertMultiple'
        $upsert.ChunkSize | Should -Be 100
        (Get-EquipmentRentalStageSetting -Settings $settings -Table account -Operation Delete).Transport | Should -Be 'Request'
        (Get-EquipmentRentalRequiredCapability $settings) | Should -Be @('Bulk.Support', 'Bulk.UpsertMultiple', 'Connect.Named', 'Request.Pipeline')
    }

    It 'applies table settings over defaults over built-in values' {
        $settings = Get-EquipmentRentalProvisioningSettings -Settings @{
            defaults = @{ Upsert = @{ ChunkSize = 200 } }
            tables   = @{ xrmt_rentalline = @{ Upsert = @{ Transport = 'Batch'; MaxDop = 2 } }; xrmt_equipment_tag = @{ Associate = @{ ChunkSize = 10 } } }
        }
        $line = Get-EquipmentRentalStageSetting -Settings $settings -Table xrmt_rentalline -Operation Upsert
        "$($line.Transport)/$($line.ChunkSize)/$($line.MaxDop)" | Should -Be 'Batch/200/2'
        $rental = Get-EquipmentRentalStageSetting -Settings $settings -Table xrmt_rental -Operation Upsert
        "$($rental.Transport)/$($rental.ChunkSize)/$($rental.MaxDop)" | Should -Be 'UpsertMultiple/200/4'
        (Get-EquipmentRentalStageSetting -Settings $settings -Table xrmt_equipment_tag -Operation Associate).ChunkSize | Should -Be 10
    }

    It 'needs no bulk capability when no table uses a bulk transport' {
        $settings = Get-EquipmentRentalProvisioningSettings -Settings @{ defaults = @{ Upsert = @{ Transport = 'Batch' } } }
        Get-EquipmentRentalRequiredCapability $settings | Should -Be @('Connect.Named', 'Request.Pipeline')
    }

    It 'rejects <Case>' -ForEach @(
        @{ Case = 'an unknown section'; Settings = @{ table = @{} }; Message = "*Unknown settings section 'table'*" }
        @{ Case = 'an unknown table'; Settings = @{ tables = @{ lead = @{} } }; Message = "*Unknown table 'lead'*" }
        @{ Case = 'an unknown operation'; Settings = @{ defaults = @{ Merge = @{} } }; Message = "*Unknown operation 'Merge'*" }
        @{ Case = 'an unknown setting'; Settings = @{ defaults = @{ Upsert = @{ Retries = 3 } } }; Message = "*unknown setting 'Retries'*" }
        @{ Case = 'an unsupported transport'; Settings = @{ tables = @{ account = @{ Delete = @{ Transport = 'UpsertMultiple' } } } }; Message = "*Delete supports Batch, Request*" }
        @{ Case = 'a zero chunk size'; Settings = @{ defaults = @{ Upsert = @{ ChunkSize = 0 } } }; Message = '*ChunkSize must be between 1 and 1000*' }
        @{ Case = 'excessive concurrency'; Settings = @{ defaults = @{ Read = @{ MaxDop = 65 } } }; Message = '*MaxDop must be between 1 and 64*' }
        @{ Case = 'a Read chunk longer than a URL allows'; Settings = @{ tables = @{ contact = @{ Read = @{ ChunkSize = 401 } } } }; Message = '*tables.contact.Read ChunkSize must be between 1 and 400*' }
    ) {
        { Get-EquipmentRentalProvisioningSettings -Settings $Settings } | Should -Throw $Message
    }
}

Describe 'PSDataverse selection' {
    BeforeAll {
        # A fake PSDataverse build, loaded in a child process so this process never loads two PSDataverse modules.
        $script:FakeModule = Join-Path $WorkRoot 'fake\PSDataverse'
        New-Item -ItemType Directory -Force $FakeModule | Out-Null
        Set-Content (Join-Path $FakeModule 'PSDataverse.psm1') @'
function Connect-Dataverse { param([string] $Url, [string] $Name, [switch] $NoDefault, [securestring] $ClientSecret) }
function Invoke-DataverseRequest { param([Parameter(ValueFromPipeline)] $InputObject, [int] $BatchSize, [int] $MaxDop, $Connection) process { } }
function Test-DataverseBulkOperationSupport { param($Connection) }
function Invoke-DataverseUpsertMultiple { param([Parameter(ValueFromPipeline)] $Rows, [string] $TableSetName, [string] $TableLogicalName, [int] $ChunkSize, [int] $MaxDop, $Connection) process { } }
function Invoke-DataverseUpdateMultiple { param([object[]] $Rows, [string] $TableSetName, [string] $TableLogicalName, [int] $ChunkSize, [int] $MaxDop, $Connection) }
'@
        New-ModuleManifest -Path (Join-Path $FakeModule 'PSDataverse.psd1') -RootModule 'PSDataverse.psm1' -ModuleVersion '9.9.9' -Prerelease 'test1' -FunctionsToExport '*'
        function script:Invoke-Selection([string] $Arguments) {
            $target = Join-Path $Sample 'scripts\EquipmentRental.Target.psm1'
            $command = "`$ErrorActionPreference='Stop'; Import-Module '$target'; try { Import-EquipmentRentalPSDataverse $Arguments | ConvertTo-Json -Depth 3 -Compress } catch { 'ERROR: ' + `$_.Exception.Message }"
            $output = pwsh -NoProfile -NonInteractive -Command $command
            if ("$output".StartsWith('ERROR: ')) { return "$output" }
            "$output" | ConvertFrom-Json
        }
    }

    It 'loads the selected path and reports its manifest version and capabilities' {
        $result = Invoke-Selection "-ModulePath '$FakeModule' -Require Bulk.UpsertMultiple"
        $result.Version | Should -Be '9.9.9-test1'
        $result.Source | Should -Be 'ModulePath'
        $result.Path | Should -Be $FakeModule
        $result.Capabilities.'Bulk.UpsertMultiple' | Should -BeTrue
        $result.Capabilities.'Request.Pipeline' | Should -BeTrue
    }

    It 'does not count an array-only bulk command as streaming' {
        (Invoke-Selection "-ModulePath '$FakeModule'").Capabilities.'Bulk.UpdateMultiple' | Should -BeFalse
        Invoke-Selection "-ModulePath '$FakeModule' -Require Bulk.UpdateMultiple" | Should -BeLike '*lacks required capabilities: Bulk.UpdateMultiple*'
    }

    It 'requires an explicit choice and never falls back' {
        Invoke-Selection '' | Should -BeLike '*Select PSDataverse explicitly*'
        Invoke-Selection "-ModulePath '$FakeModule' -UseInstalled" | Should -BeLike '*Select PSDataverse explicitly*'
        Invoke-Selection "-ModulePath '$(Join-Path $WorkRoot 'missing')'" | Should -BeLike '*was not found*'
    }
}

Describe 'Write payloads' {
    BeforeAll {
        $script:Rows = @{}
        foreach ($table in $Model.Tables.Keys) { $Rows[$table] = @(Read-Rows $Minimal $table) }
        function script:Body([string] $Table, [string] $Key, [switch] $Create) {
            $row = $Rows[$Table] | Where-Object { $_[$Model.Tables[$Table].Key] -eq $Key } | Select-Object -First 1
            New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables[$Table] -Row $row -Create:$Create
        }
    }

    It 'keeps integral numbers integral so choice and whole-number columns serialize without a fraction' {
        $body = Body 'xrmt_location' 'LOC-AMS' -Create
        $body['xrmt_locationtype'] | Should -BeOfType [int]
        $body['xrmt_capacity'] | Should -BeOfType [int]
        $body['xrmt_latitude'] | Should -BeOfType [decimal]
        $body['xrmt_latitude'] | Should -Be ([decimal]::Parse('52.3676', [Globalization.CultureInfo]::InvariantCulture))
    }

    It 'binds a polymorphic lookup through the navigation property of the referenced table' {
        $contactParent = $Rows['contact'] | Where-Object { $_['_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'] -eq 'contact' } | Select-Object -First 1
        $body = New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables['contact'] -Row $contactParent
        $body['parentcustomerid_contact@odata.bind'] | Should -Be "/contacts($($contactParent['_parentcustomerid_value']))"
        $body.Keys | Should -Not -Contain 'parentcustomerid_account@odata.bind'
        $rental = Body xrmt_rental 'R-C001'
        $rental['xrmt_CustomerId_account@odata.bind'] | Should -Match '^/accounts\([0-9a-f-]{36}\)$'
    }

    It 'never writes the deferred primary contact, the primary key or calculated columns' {
        (Body account 'ER-A-NORTHWIND').Keys | Should -Not -Contain 'primarycontactid@odata.bind'
        (Body account 'ER-A-NORTHWIND').Keys | Should -Not -Contain 'accountid'
        $line = Body xrmt_rentalline 'R-C001/1'
        $line.Keys | Should -Not -Contain 'xrmt_days'
        $line.Keys | Should -Not -Contain 'xrmt_linetotal'
        $line['xrmt_RentalId@odata.bind'] | Should -Match '^/xrmt_rentals\('
    }

    It 'omits inactive states, which Dataverse rejects on create, and keeps active custom statuses' {
        $returned = $Rows['xrmt_rental'] | Where-Object { $_['statecode'] -eq 1 } | Select-Object -First 1
        $body = New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables['xrmt_rental'] -Row $returned -Create
        $body.Keys | Should -Not -Contain 'statecode'
        $body.Keys | Should -Not -Contain 'statuscode'
        $onRent = $Rows['xrmt_equipment'] | Where-Object { $_['statuscode'] -eq 128810000 } | Select-Object -First 1
        $body = New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables['xrmt_equipment'] -Row $onRent
        "$($body['statecode'])/$($body['statuscode'])" | Should -Be '0/128810000'
    }

    It 'sends overriddencreatedon on create only' {
        (Body xrmt_tag (($Rows['xrmt_tag'])[0]['xrmt_name']) -Create)['overriddencreatedon'] | Should -Not -BeNullOrEmpty
        (Body xrmt_tag (($Rows['xrmt_tag'])[0]['xrmt_name'])).Keys | Should -Not -Contain 'overriddencreatedon'
    }

    It 'writes empty data columns as null and leaves empty lookups to the clear stage' {
        $withoutPhone = $Rows['contact'] | Where-Object { $null -eq $_['telephone1'] } | Select-Object -First 1
        $body = New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables['contact'] -Row $withoutPhone
        $body.Contains('telephone1') | Should -BeTrue
        $body['telephone1'] | Should -BeNullOrEmpty
        $withoutParent = $Rows['contact'] | Where-Object { $null -eq $_['_parentcustomerid_value'] } | Select-Object -First 1
        $body = New-EquipmentRentalUpsertBody -Model $Model -Table $Model.Tables['contact'] -Row $withoutParent
        @($body.Keys | Where-Object { $_ -like '*@odata.bind' }) | Should -BeNullOrEmpty
    }

    It 'keeps exact decimal values' {
        $value = (Read-Rows $Minimal 'xrmt_location' | Where-Object { $null -ne $_['xrmt_latitude'] } | Select-Object -First 1)['xrmt_latitude']
        $value | Should -BeOfType [decimal]
    }
}

Describe 'Plans' {
    It 'creates everything in an empty environment' {
        $live = New-Live @{} @() $MinimalIndex
        $plan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $Minimal -Live $live -Index $MinimalIndex
        ($plan.Tables.Values | ForEach-Object { $_.Creates.Count } | Measure-Object -Sum).Sum | Should -Be 129
        ($plan.Tables.Values | ForEach-Object { $_.States.Count } | Measure-Object -Sum).Sum | Should -Be 22
        $plan.Tables['account'].Deferred.Count | Should -Be 4
        $plan.Associate.Count | Should -Be 23
        $plan.Writes | Should -Be 178
    }

    It 'writes nothing when the environment already matches' {
        $result = Get-ConvergedPlan
        $result.Plan.Writes | Should -Be 0
        $result.Plan.Drift | Should -Be 0
        Test-EquipmentRentalFixture -Plan $result.Plan -Live $result.Live -Manifest $Manifest | Should -BeNullOrEmpty
    }

    It 'updates only the row whose data changed' {
        $result = Get-ConvergedPlan { param($rows) (Find-Row $rows xrmt_rental 'R-C001')['xrmt_notes'] = 'edited in a demo' }
        $result.Plan.Writes | Should -Be 1
        $result.Plan.Tables['xrmt_rental'].Updates | Should -Be 1
        (Test-EquipmentRentalFixture -Plan $result.Plan -Live $result.Live -Manifest $Manifest) | Should -Contain 'pending: xrmt_rental Update 1'
    }

    It 'treats equal values in different representations as unchanged' {
        $result = Get-ConvergedPlan {
            param($rows)
            $equipment = $rows['xrmt_equipment'] | Where-Object { $_['xrmt_requirements'] -like '*,*' } | Select-Object -First 1
            $equipment['xrmt_requirements'] = (($equipment['xrmt_requirements'] -split ',') | Sort-Object -Descending) -join ','
            $equipment['xrmt_dailyrate'] = [decimal]::Parse("$($equipment['xrmt_dailyrate'])0000", [Globalization.CultureInfo]::InvariantCulture)
        }
        $result.Plan.Writes | Should -Be 0
    }

    It 'repoints a changed lookup with an upsert' {
        $result = Get-ConvergedPlan {
            param($rows)
            $rental = Find-Row $rows xrmt_rental 'R-C001'
            $rental['_xrmt_returnlocationid_value'] = ($rows['xrmt_location'] | Where-Object { $_['xrmt_locationid'] -ne $rental['_xrmt_returnlocationid_value'] } | Select-Object -First 1)['xrmt_locationid']
        }
        $result.Plan.Tables['xrmt_rental'].Upserts.Count | Should -Be 1
    }

    It 'clears a lookup that must become empty with a $ref delete on the live target''s navigation property' {
        $result = Get-ConvergedPlan {
            param($rows)
            $contact = $rows['contact'] | Where-Object { $null -eq $_['_parentcustomerid_value'] } | Select-Object -First 1
            $contact['_parentcustomerid_value'] = $rows['contact'][0]['contactid']
            $contact['_parentcustomerid_value@Microsoft.Dynamics.CRM.lookuplogicalname'] = 'contact'
        }
        $result.Plan.Writes | Should -Be 1
        $clear = $result.Plan.Tables['contact'].Clears[0]
        $clear.Navigation | Should -Be 'parentcustomerid_contact'
        $stage = Get-EquipmentRentalStage $result.Plan
        $stage.Kind | Should -Be 'ClearLookup'
        $item = Get-EquipmentRentalStageItem -Model $Model -Plan $result.Plan -Stage $stage -DatasetDirectory $Minimal -BaseUrl 'https://example.crm.dynamics.com/'
        "$($item.Method) $($item.Uri)" | Should -Be "DELETE contacts($($clear.Id))/parentcustomerid_contact/`$ref"
    }

    It 'sets an inactive state with a separate update and does not upsert the row' {
        $result = Get-ConvergedPlan { param($rows) $rental = Find-Row $rows xrmt_rental 'R-C001'; $rental['statecode'] = 0; $rental['statuscode'] = 1 }
        $result.Plan.Writes | Should -Be 1
        $result.Plan.Tables['xrmt_rental'].States.Count | Should -Be 1
        $result.Plan.Tables['xrmt_rental'].Upserts.Count | Should -Be 0
    }

    It 'reactivates through the upsert when the desired state is active' {
        $result = Get-ConvergedPlan {
            param($rows)
            $active = $rows['xrmt_rental'] | Where-Object { $_['statecode'] -eq 0 } | Select-Object -First 1
            $active['statecode'] = 1; $active['statuscode'] = 2
        }
        $result.Plan.Tables['xrmt_rental'].Upserts.Count | Should -Be 1
        $result.Plan.Tables['xrmt_rental'].States.Count | Should -Be 0
    }

    It 'repairs a wrong primary contact in the deferred stage only' {
        $result = Get-ConvergedPlan {
            param($rows)
            $account = $rows['account'] | Where-Object { $_['_primarycontactid_value'] } | Select-Object -First 1
            $account['_primarycontactid_value'] = ($rows['contact'] | Where-Object { $_['contactid'] -ne $account['_primarycontactid_value'] } | Select-Object -First 1)['contactid']
        }
        $result.Plan.Writes | Should -Be 1
        $result.Plan.Tables['account'].Deferred.Count | Should -Be 1
    }

    It 'associates missing pairs and disassociates extra fixture pairs only' {
        $result = Get-ConvergedPlan {
            param($rows, $pairs)
            $removed = $pairs[0]
            $pairs.RemoveAt(0)
            $used = [Collections.Generic.HashSet[string]]::new()
            foreach ($pair in $pairs) { [void]$used.Add("$($pair['xrmt_equipmentid'])|$($pair['xrmt_tagid'])") }
            $extra = foreach ($tag in $rows['xrmt_tag']) { if (-not $used.Contains("$($removed['xrmt_equipmentid'])|$($tag['xrmt_tagid'])") -and $tag['xrmt_tagid'] -ne $removed['xrmt_tagid']) { $tag; break } }
            $pairs.Add([ordered]@{ xrmt_equipmentid = $removed['xrmt_equipmentid']; xrmt_tagid = $extra['xrmt_tagid'] })
            $pairs.Add([ordered]@{ xrmt_equipmentid = [guid]::NewGuid().ToString(); xrmt_tagid = $extra['xrmt_tagid'] })
        }
        $result.Plan.Associate.Count | Should -Be 1
        $result.Plan.Disassociate.Count | Should -Be 1
        $result.Live.ForeignPairs | Should -Be 1
    }

    It 'stops on a foreign row that uses a fixture key and ignores unrelated foreign rows' {
        $result = Get-ConvergedPlan {
            param($rows)
            $rows['xrmt_tag'].Add([ordered]@{ xrmt_tagid = [guid]::NewGuid().ToString(); xrmt_name = 'Heavy'.ToUpperInvariant(); statecode = 0; statuscode = 1 })
            $rows['xrmt_tag'].Add([ordered]@{ xrmt_tagid = [guid]::NewGuid().ToString(); xrmt_name = 'Someone else''s tag'; statecode = 0; statuscode = 1 })
            $rows['contact'].Add([ordered]@{ contactid = [guid]::NewGuid().ToString(); firstname = 'Pre'; lastname = 'Existing'; emailaddress1 = 'someone@contoso.example'; statecode = 0; statuscode = 1 })
        }
        $conflict = @($result.Plan.Conflicts)
        $tagWords = (Read-Rows $Minimal 'xrmt_tag' | ForEach-Object { $_['xrmt_name'] })
        if ($tagWords -contains 'Heavy') { $conflict.Count | Should -Be 1; $conflict[0].Table | Should -Be 'xrmt_tag' }
        $result.Plan.Tables['contact'].Foreign | Should -Be 1
        $result.Plan.Tables['contact'].Removals.Count | Should -Be 0
    }

    It 'reports a row at a fixture ID with another key as a conflict' {
        $result = Get-ConvergedPlan { param($rows) (Find-Row $rows xrmt_rental 'R-C001')['xrmt_rentalnumber'] = 'R-OTHER' }
        @($result.Plan.Conflicts).Count | Should -Be 1
    }

    It 'reports createdon drift, which an update cannot repair' {
        $result = Get-ConvergedPlan { param($rows) (Find-Row $rows xrmt_rental 'R-C001')['createdon'] = '2026-01-01T00:00:00Z' }
        $result.Plan.Writes | Should -Be 0
        $result.Plan.Drift | Should -Be 1
        Test-EquipmentRentalFixture -Plan $result.Plan -Live $result.Live -Manifest $Manifest | Should -BeLike 'drift: xrmt_rental 1 row(s)*'
    }

    It 'plans the removal of every fixture row and pair for cleanup' {
        $live = New-Live (ConvertTo-LiveRows $Minimal) $MinimalPairs $EmptyIndex
        $plan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $null -Live $live -Index $EmptyIndex
        ($plan.Tables.Values | ForEach-Object { $_.Removals.Count } | Measure-Object -Sum).Sum | Should -Be 129
        $plan.Disassociate.Count | Should -Be 23
        ($plan.Tables.Values | ForEach-Object { $_.Upserts.Count + $_.States.Count + $_.Deferred.Count + $_.Clears.Count } | Measure-Object -Sum).Sum | Should -Be 0
        $plan.Writes | Should -Be 152
        Test-EquipmentRentalFixture -Plan $plan -Live (New-Live @{} @() $EmptyIndex) | Should -Contain 'pending: account Remove 5'
    }
}

Describe 'Stages' {
    BeforeAll {
        $live = New-Live @{} @() $MinimalIndex
        $script:CreatePlan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $Minimal -Live $live -Index $MinimalIndex
        $script:CreateStages = Get-EquipmentRentalStage $CreatePlan
        $cleanupLive = New-Live (ConvertTo-LiveRows $Minimal) $MinimalPairs $EmptyIndex
        $script:CleanupPlan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $null -Live $cleanupLive -Index $EmptyIndex
        $script:CleanupStages = Get-EquipmentRentalStage $CleanupPlan
        function script:Position([object[]] $Stages, [string] $Name) { [array]::FindIndex($Stages, [Predicate[object]] { param($s) $s.Name -eq $Name }) }
    }

    It 'orders creation by dependency' {
        $names = $CreateStages.Name
        (Position $CreateStages 'Upsert account') | Should -BeLessThan (Position $CreateStages 'Upsert contact L0')
        (Position $CreateStages 'Upsert contact L1') | Should -BeLessThan (Position $CreateStages 'Deferred account')
        (Position $CreateStages 'Upsert xrmt_equipment') | Should -BeLessThan (Position $CreateStages 'Associate xrmt_equipment_tag')
        (Position $CreateStages 'Upsert xrmt_rental') | Should -BeLessThan (Position $CreateStages 'Upsert xrmt_rentalline')
        (Position $CreateStages 'Upsert xrmt_rentalline') | Should -BeLessThan (Position $CreateStages 'State xrmt_rental')
        $names | Should -Not -Contain 'Delete account'
        ($CreateStages | Measure-Object -Property Count -Sum).Sum | Should -Be $CreatePlan.Writes
    }

    It 'writes self-referencing tables parents first, one level per stage' {
        $levels = @($CreateStages | Where-Object Table -EQ 'xrmt_equipmentcategory')
        $levels.Level | Should -Be @(0, 1, 2)
        foreach ($stage in $levels) {
            foreach ($item in Get-EquipmentRentalStageItem -Model $Model -Plan $CreatePlan -Stage $stage -DatasetDirectory $Minimal -BaseUrl 'https://example.crm.dynamics.com/') {
                $parent = $item.Body['xrmt_ParentCategoryId@odata.bind']
                if ($parent) { $CreatePlan.Tables['xrmt_equipmentcategory'].Levels[($parent -replace '^.*\((.*)\)$', '$1')] | Should -Be ($stage.Level - 1) }
            }
        }
    }

    It 'removes children before parents and hierarchies leaves first' {
        $deletes = @($CleanupStages | Where-Object Kind -EQ 'Delete').Table | Select-Object -Unique
        $deletes | Should -Be @('xrmt_rentalline', 'xrmt_rental', 'xrmt_equipment', 'contact', 'account', 'xrmt_tag', 'xrmt_location', 'xrmt_equipmentcategory')
        @($CleanupStages | Where-Object Table -EQ 'xrmt_equipmentcategory').Level | Should -Be @(2, 1, 0)
        (Position $CleanupStages 'Disassociate xrmt_equipment_tag') | Should -BeLessThan (Position $CleanupStages 'Delete xrmt_equipment')
    }

    It 'builds requests with deterministic URLs, $ref bodies and If-Match on updates' {
        $associate = $CreateStages | Where-Object Kind -EQ 'Associate'
        $item = @(Get-EquipmentRentalStageItem -Model $Model -Plan $CreatePlan -Stage $associate -DatasetDirectory $Minimal -BaseUrl 'https://example.crm.dynamics.com/')[0]
        $item.Method | Should -Be 'POST'
        $item.Uri | Should -Match '^xrmt_equipments\([0-9a-f-]{36}\)/xrmt_equipment_tag/\$ref$'
        $item.Body['@odata.id'] | Should -Match '^https://example\.crm\.dynamics\.com/api/data/v9\.2/xrmt_tags\([0-9a-f-]{36}\)$'
        $state = $CreateStages | Where-Object Name -EQ 'State xrmt_rental'
        $item = @(Get-EquipmentRentalStageItem -Model $Model -Plan $CreatePlan -Stage $state -DatasetDirectory $Minimal -BaseUrl 'https://example.crm.dynamics.com/')[0]
        $item.Headers['If-Match'] | Should -Be '*'
        $item.Body['statecode'] | Should -Be 1
        $disassociate = $CleanupStages | Where-Object Kind -EQ 'Disassociate'
        $item = @(Get-EquipmentRentalStageItem -Model $Model -Plan $CleanupPlan -Stage $disassociate -DatasetDirectory $null -BaseUrl 'https://example.crm.dynamics.com/')[0]
        "$($item.Method) $($item.Uri)" | Should -Match '^DELETE xrmt_equipments\([0-9a-f-]{36}\)/xrmt_equipment_tag\([0-9a-f-]{36}\)/\$ref$'
    }
}

Describe 'Dataset transitions' {
    It 'moves from Demo to Minimal by upserting the target, then removing Demo-only rows' {
        $live = New-Live (ConvertTo-LiveRows $Demo) @(Read-Rows $Demo 'xrmt_equipment_tag') $MinimalIndex
        $plan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $Minimal -Live $live -Index $MinimalIndex
        @($plan.Conflicts).Count | Should -Be 0
        $demoIndex = Get-EquipmentRentalDatasetIndex -Model $Model -DatasetDirectory $Demo
        foreach ($table in $Model.Tables.Values) {
            $entry = $plan.Tables[$table.Name]
            $entry.Removals.Count | Should -Be ($demoIndex.Keys[$table.Name].Count - @($demoIndex.Keys[$table.Name].Keys | Where-Object { $MinimalIndex.Keys[$table.Name].ContainsKey($_) }).Count)
            foreach ($id in $entry.Removals) { $MinimalIndex.Keys[$table.Name].ContainsKey($id) | Should -BeFalse }
        }
        # No target row is written with a reference to a row that will be removed.
        $removed = [Collections.Generic.HashSet[string]]::new()
        foreach ($entry in $plan.Tables.Values) { foreach ($id in $entry.Removals) { [void]$removed.Add($id) } }
        $stages = Get-EquipmentRentalStage $plan
        foreach ($stage in $stages | Where-Object Kind -In 'Upsert', 'Deferred') {
            foreach ($item in Get-EquipmentRentalStageItem -Model $Model -Plan $plan -Stage $stage -DatasetDirectory $Minimal -BaseUrl 'https://example.crm.dynamics.com/') {
                foreach ($key in $item.Body.Keys | Where-Object { $_ -like '*@odata.bind' }) {
                    $removed.Contains(($item.Body[$key] -replace '^.*\((.*)\)$', '$1')) | Should -BeFalse
                }
            }
        }
        $firstRemoval = [array]::FindIndex([object[]]$stages, [Predicate[object]] { param($s) $s.Kind -in 'Disassociate', 'Delete' })
        $lastWrite = [array]::FindLastIndex([object[]]$stages, [Predicate[object]] { param($s) $s.Kind -notin 'Disassociate', 'Delete' })
        $lastWrite | Should -BeLessThan $firstRemoval
    }

    It 'moves from Minimal to Demo without removing rows' {
        $demoIndex = Get-EquipmentRentalDatasetIndex -Model $Model -DatasetDirectory $Demo
        $live = New-Live (ConvertTo-LiveRows $Minimal) $MinimalPairs $demoIndex
        $plan = New-EquipmentRentalProvisioningPlan -Model $Model -DatasetDirectory $Demo -Live $live -Index $demoIndex
        ($plan.Tables.Values | ForEach-Object { $_.Removals.Count } | Measure-Object -Sum).Sum | Should -Be 0
        @($plan.Conflicts).Count | Should -Be 0
    }
}

Describe 'Write execution' {
    BeforeAll {
        $script:Target = [pscustomobject]@{ Url = 'https://example.crm.dynamics.com/'; Connection = 'fake' }
        $script:Settings = Get-EquipmentRentalProvisioningSettings
        $script:Plan = (Get-ConvergedPlan { param($rows) foreach ($tag in $rows['xrmt_tag']) { $tag['xrmt_color'] = '#000000' } }).Plan
        $script:Stage = Get-EquipmentRentalStage $Plan | Where-Object Name -EQ 'Upsert xrmt_tag'
        $script:Removal = [pscustomobject]@{ Name = 'Delete xrmt_tag'; Kind = 'Delete'; Table = 'xrmt_tag'; Operation = 'Delete'; Level = $null; Count = 3 }
        $script:RemovalPlan = [pscustomobject]@{ Tables = @{ xrmt_tag = [pscustomobject]@{ Removals = @('a', 'b', 'c'); RemovalLevels = @{} } } }

        function script:New-OperationError([string] $ContentId, [string] $Message) {
            $exception = [Exception]::new($Message)
            $exception | Add-Member -NotePropertyName Operation -NotePropertyValue ([pscustomobject]@{ ContentId = $ContentId; FailureContext = $null })
            [Management.Automation.ErrorRecord]::new($exception, 'OperationFailed', 'InvalidOperation', $null)
        }
        # Stand-ins for the PSDataverse commands, so Pester can mock them in the provisioning module.
        function global:Invoke-DataverseRequest { param([Parameter(ValueFromPipeline)] $InputObject, [int] $BatchSize, [int] $MaxDop, $Connection, [switch] $AutoPaginate) process { } }
        function global:Invoke-DataverseUpsertMultiple { [CmdletBinding(SupportsShouldProcess)] param([Parameter(ValueFromPipeline)] $Rows, [string] $TableSetName, [string] $TableLogicalName, [int] $ChunkSize, [int] $MaxDop, $Connection) process { } }
    }
    AfterAll {
        Remove-Item Function:\Invoke-DataverseRequest, Function:\Invoke-DataverseUpsertMultiple -ErrorAction SilentlyContinue
    }

    It 'streams rows with the primary key into the bulk command and maps a failed chunk to its rows' {
        $script:Received = [Collections.Generic.List[object]]::new()
        Mock Invoke-DataverseUpsertMultiple -ModuleName EquipmentRental.Provisioning {
            $Received.Add($Rows)
            if ($Received.Count -eq 2) {
                $context = [pscustomobject]@{ StartIndex = 1; EndIndex = 1; InputRows = @($Rows) }
                Write-Error -ErrorRecord ([Management.Automation.ErrorRecord]::new([Exception]::new('0x80044331 A validation error occurred.'), 'ChunkFailed', 'InvalidOperation', $context))
            }
        }
        $result = Invoke-EquipmentRentalWriteStage -Target $Target -Model $Model -Plan $Plan -Stage $Stage -Settings $Settings -DatasetDirectory $Minimal -Confirm:$false
        $Received.Count | Should -Be 6
        @($Received[0].Keys)[0] | Should -Be 'xrmt_tagid'
        $result.Succeeded | Should -Be 5
        $result.Rejected | Should -Be 1
        $result.Failed | Should -Be 1
        $result.Errors[0].Id | Should -Be $Received[1]['xrmt_tagid']
        $result.Transport | Should -Be 'UpsertMultiple'
    }

    It 'treats items as ambiguous when the bulk command stops without a definitive answer' {
        Mock Invoke-DataverseUpsertMultiple -ModuleName EquipmentRental.Provisioning { throw [TimeoutException]::new('The operation was canceled.') }
        $result = Invoke-EquipmentRentalWriteStage -Target $Target -Model $Model -Plan $Plan -Stage $Stage -Settings $Settings -DatasetDirectory $Minimal -Confirm:$false
        $result.Succeeded | Should -Be 0
        $result.Ambiguous | Should -Be 6
        $result.Errors[0].Kind | Should -Be 'Ambiguous'
    }

    It 'confirms requests by content ID and counts a missing row as removed' {
        Mock Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning {
            if ($InputObject.ContentId -eq '2') { Write-Error -ErrorRecord (New-OperationError '2' "0x80040217 Entity 'xrmt_tag' With Id = b Does Not Exist") }
            else { [pscustomobject]@{ ContentId = $InputObject.ContentId; StatusCode = 204; Error = $null } }
        }
        $result = Invoke-EquipmentRentalWriteStage -Target $Target -Model $Model -Plan $RemovalPlan -Stage $Removal -Settings $Settings -Confirm:$false
        $result.Succeeded | Should -Be 3
        $result.NotFound | Should -Be 1
        $result.Failed | Should -Be 0
        Should -Invoke Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning -ParameterFilter { $BatchSize -eq 0 -and $MaxDop -eq 4 }
    }

    It 'fails the stage when Dataverse rejects a request' {
        Mock Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning {
            if ($InputObject.ContentId -eq '3') { Write-Error -ErrorRecord (New-OperationError '3' '0x80040227 The object you tried to delete is associated with another object ----> at Stack.Trace()') }
            else { [pscustomobject]@{ ContentId = $InputObject.ContentId; StatusCode = 204; Error = $null } }
        }
        $result = Invoke-EquipmentRentalWriteStage -Target $Target -Model $Model -Plan $RemovalPlan -Stage $Removal -Settings $Settings -Confirm:$false
        $result.Rejected | Should -Be 1
        $result.Failed | Should -Be 1
        $result.Errors[0].Id | Should -Be 'c'
        $result.Errors[0].Message | Should -Not -BeLike '*Stack.Trace*'
    }

    It 'writes nothing under -WhatIf' {
        Mock Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning { throw 'must not be called' }
        Invoke-EquipmentRentalWriteStage -Target $Target -Model $Model -Plan $RemovalPlan -Stage $Removal -Settings $Settings -WhatIf | Should -BeNullOrEmpty
        Should -Invoke Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning -Times 0 -Exactly
    }
}

Describe 'Failure classification' {
    It 'classifies <Message> as <Kind>' -ForEach @(
        @{ Message = "0x80040217 Entity 'account' With Id = 1 Does Not Exist"; Kind = 'NotFound' }
        @{ Message = 'Response status code does not indicate success: 404 (Not Found).'; Kind = 'NotFound' }
        @{ Message = '0x80048408 Status code 2 is not valid for state code Active'; Kind = 'Rejected' }
        @{ Message = 'The operation was canceled.'; Kind = 'Ambiguous' }
        @{ Message = 'An error occurred while sending the request.'; Kind = 'Ambiguous' }
    ) {
        Get-EquipmentRentalFailureKind $Message | Should -Be $Kind
    }

    It 'keeps one line without stack traces or bearer tokens' {
        $text = Format-EquipmentRentalError "Failed`r`n  with Authorization: Bearer abc.def-ghi ----> System.Exception at X.Y()" -MaximumLength 300
        $text | Should -Be 'Failed with Authorization: Bearer ***'
    }

    It 'keeps the inner payload error and drops the help link' {
        $message = "0x80048d19 Error identified in Payload provided by the user for Entity :'xrmt_locations', For more information on this error please follow this help link https://go.microsoft.com/fwlink/?linkid=2195293  ---->  InnerException : Microsoft.OData.ODataException: Cannot convert the literal '1.0' to the expected type 'Edm.Int32'. ---> Microsoft.OData.ODataException: x`r`n   at A.B()"
        Format-EquipmentRentalError $message | Should -Be "0x80048d19 Error identified in Payload provided by the user for Entity :'xrmt_locations' (Cannot convert the literal '1.0' to the expected type 'Edm.Int32'.)"
    }

    It 'maps errors from bulk failure contexts, operations and change sets' {
        $ids = [Collections.Generic.List[string]]::new([string[]]@('a', 'b', 'c', 'd'))
        $context = [pscustomobject]@{ StartIndex = 2; EndIndex = 3; InputRows = @() }
        Get-EquipmentRentalFailedId -ErrorRecord ([Management.Automation.ErrorRecord]::new([Exception]::new('x'), 'x', 'InvalidOperation', $context)) -Ids $ids | Should -Be @('c', 'd')
        Get-EquipmentRentalFailedId -ErrorRecord (New-OperationError '2' 'x') -Ids $ids | Should -Be @('b')
        $exception = [Exception]::new('batch')
        $exception | Add-Member -NotePropertyName Batch -NotePropertyValue ([pscustomobject]@{ ChangeSet = [pscustomobject]@{ Operations = @([pscustomobject]@{ ContentId = '1' }, [pscustomobject]@{ ContentId = '4' }) } })
        Get-EquipmentRentalFailedId -ErrorRecord ([Management.Automation.ErrorRecord]::new($exception, 'x', 'InvalidOperation', $null)) -Ids $ids | Should -Be @('a', 'd')
        Get-EquipmentRentalFailedId -ErrorRecord ([Management.Automation.ErrorRecord]::new([Exception]::new('?'), 'x', 'InvalidOperation', $null)) -Ids $ids | Should -BeNullOrEmpty
    }
}

Describe 'Foreign reference allowances' {
    BeforeAll {
        $script:Me = '11111111-1111-1111-1111-111111111111'
        $script:Other = '22222222-2222-2222-2222-222222222222'
        $script:Removed = 'aaaaaaaa-0000-0000-0000-000000000001'
        $script:Kept = 'bbbbbbbb-0000-0000-0000-000000000002'
    }

    It 'rule <Table> accepts <Row>: <Expected>' -ForEach @(
        @{ Table = 'customeraddress'; Row = @{ addressnumber = 3; _createdby_value = 'me'; _modifiedby_value = 'me' }; Expected = $true }
        @{ Table = 'customeraddress'; Row = @{ addressnumber = 3; _createdby_value = 'me'; _modifiedby_value = 'other' }; Expected = $false }
        @{ Table = 'customeraddress'; Row = @{ addressnumber = 3; _createdby_value = 'other'; _modifiedby_value = 'me' }; Expected = $false }
        @{ Table = 'customeraddress'; Row = @{ addressnumber = 4; _createdby_value = 'me'; _modifiedby_value = 'me' }; Expected = $false }
        @{ Table = 'post'; Row = @{ source = 1; _createdonbehalfby_value = 'me'; _regardingobjectid_value = 'removed' }; Expected = $true }
        @{ Table = 'post'; Row = @{ source = 1; _createdonbehalfby_value = 'other'; _regardingobjectid_value = 'removed' }; Expected = $false }
        @{ Table = 'post'; Row = @{ source = 1; _regardingobjectid_value = 'removed' }; Expected = $false }
        @{ Table = 'post'; Row = @{ source = 1; _createdonbehalfby_value = 'me'; _regardingobjectid_value = 'kept' }; Expected = $false }
        @{ Table = 'post'; Row = @{ source = 2; _createdonbehalfby_value = 'me'; _regardingobjectid_value = 'removed' }; Expected = $false }
        @{ Table = 'deleteditemreference'; Row = @{ _createdby_value = 'me' }; Expected = $true }
        @{ Table = 'deleteditemreference'; Row = @{ _createdby_value = 'other' }; Expected = $false }
        @{ Table = 'deleteditemreference'; Row = @{ }; Expected = $false }
        @{ Table = 'postrole'; Row = @{ 'post.source' = 1; 'post.createdonbehalfby' = 'me'; 'post.regardingobjectid' = 'removed' }; Expected = $true }
        @{ Table = 'postrole'; Row = @{ 'post.source' = 1; 'post.createdonbehalfby' = 'other'; 'post.regardingobjectid' = 'removed' }; Expected = $false }
        @{ Table = 'postrole'; Row = @{ 'post.source' = 1; 'post.createdonbehalfby' = 'me'; 'post.regardingobjectid' = 'kept' }; Expected = $false }
        @{ Table = 'postrole'; Row = @{ 'post.source' = 2; 'post.createdonbehalfby' = 'me'; 'post.regardingobjectid' = 'removed' }; Expected = $false }
        @{ Table = 'postrole'; Row = @{ }; Expected = $false }
        @{ Table = 'postregarding'; Row = @{ regardingobjectid = 'removed' }; Expected = $true }
        @{ Table = 'postregarding'; Row = @{ regardingobjectid = 'kept' }; Expected = $false }
    ) {
        $names = @{ me = $Me.ToUpperInvariant(); other = $Other; removed = $Removed.ToUpperInvariant(); kept = $Kept }
        $values = [ordered]@{}
        foreach ($key in $Row.Keys) { $values[$key] = if ($names.ContainsKey([string]$Row[$key])) { $names[[string]$Row[$key]] } else { $Row[$key] } }
        $context = [pscustomobject]@{ RemovalIds = [Collections.Generic.HashSet[string]]::new([string[]]@($Removed), [StringComparer]::OrdinalIgnoreCase); UserId = $Me }
        $rule = & (Get-Module EquipmentRental.Provisioning) { param($Name) $script:SystemDependents[$Name] } $Table
        [bool](& $rule.Test $values $context) | Should -Be $Expected
    }

    It 'has no allowance for user-data tables or Outlook tracking' {
        $tables = & (Get-Module EquipmentRental.Provisioning) { @($script:SystemDependents.Keys) }
        foreach ($table in 'task', 'annotation', 'activitypointer', 'contact', 'account', 'listmember', 'xrmt_rental', 'postcomment', 'postlike', 'subscriptionmanuallytrackedobject') {
            $tables | Should -Not -Contain $table
        }
    }

    It 'scopes every core and generated <Table> key' -ForEach @(@{ Table = 'account' }, @{ Table = 'contact' }) {
        $scope = & (Get-Module EquipmentRental.Provisioning) { param($Name) $script:ReferenceScopes[$Name] } $Table
        $keys = @(Read-Rows $Demo $Table | ForEach-Object { $_[$Model.Tables[$Table].Key] })
        $keys.Count | Should -BeGreaterThan 10
        foreach ($key in $keys) { & $scope.Test $key | Should -BeTrue -Because $key }
        & $scope.Test 'someone@example.com' | Should -BeFalse
    }

    It 'groups relationships of one referencing table into one query joined to the fixture scope' {
        $fetch = New-EquipmentRentalGroupedReferenceQuery -Definition ([pscustomobject]@{ LogicalName = 'email'; PrimaryIdAttribute = 'activityid' }) -Attributes @('createdby') -Links @(
            [pscustomobject]@{ Table = 'account'; TableId = 'accountid'; Attribute = 'regardingobjectid'; Alias = 'l0'; Scope = '<condition attribute="accountnumber" operator="like" value="ER-A%" />' }
            [pscustomobject]@{ Table = 'xrmt_rental'; TableId = 'xrmt_rentalid'; Attribute = 'regardingobjectid'; Alias = 'l1'; Scope = '' })
        $xml = [xml]$fetch
        $xml.fetch.count | Should -Be '5000'
        $xml.fetch.entity.name | Should -Be 'email'
        @($xml.fetch.entity.attribute.name) | Should -Be @('activityid', 'createdby')
        $xml.fetch.entity.order.attribute | Should -Be 'activityid'
        @($xml.fetch.entity.'link-entity' | ForEach-Object { "$($_.name)|$($_.from)|$($_.to)|$($_.'link-type')|$($_.alias)" }) | Should -Be @('account|accountid|regardingobjectid|outer|l0', 'xrmt_rental|xrmt_rentalid|regardingobjectid|outer|l1')
        $xml.fetch.entity.'link-entity'[0].filter.condition.value | Should -Be 'ER-A%'
        $xml.fetch.entity.'link-entity'[1].filter | Should -BeNullOrEmpty
        $xml.fetch.entity.filter.type | Should -Be 'or'
        @($xml.fetch.entity.filter.condition | ForEach-Object { "$($_.entityname).$($_.attribute) $($_.operator)" }) | Should -Be @('l0.accountid not-null', 'l1.xrmt_rentalid not-null')
    }

    It 'joins a table that refuses queries from the deleted table' {
        $fetch = New-EquipmentRentalJoinedReferenceQuery -Definition ([pscustomobject]@{ LogicalName = 'contact'; PrimaryIdAttribute = 'contactid' }) `
            -Probe ([pscustomobject]@{ Entity = 'postrole'; Attribute = 'regardingobjectid' }) -ReferencingDefinition ([pscustomobject]@{ PrimaryIdAttribute = 'postroleid' }) -Ids @('c1', 'c2')
        $fetch | Should -BeLike '*<condition attribute="contactid" operator="in"><value>c1</value><value>c2</value></condition>*'
        $fetch | Should -BeLike '*<link-entity name="postrole" from="regardingobjectid" to="contactid" link-type="inner" alias="ref">*<attribute name="createdonbehalfby" />*'
    }
}

Describe 'Foreign reference check' {
    BeforeAll {
        $script:Me = '11111111-1111-1111-1111-111111111111'
        $script:Other = '22222222-2222-2222-2222-222222222222'
        $script:Target = [pscustomobject]@{ Url = 'https://example.crm.dynamics.com/'; Connection = 'fake'; UserId = [guid]$Me }
        $script:Settings = Get-EquipmentRentalProvisioningSettings
        $script:ProvisioningModule = Get-Module EquipmentRental.Provisioning
        function global:Invoke-DataverseRequest { param([Parameter(ValueFromPipeline)] $InputObject, [int] $BatchSize, [int] $MaxDop, $Connection, [switch] $AutoPaginate) process { } }

        # Fixture state: Live tables (all model tables, contacts c1..cN in scope) and a plan removing some contacts.
        function script:New-FakeLive([string[]] $Contacts, [hashtable] $Foreign = @{}) {
            $tables = [ordered]@{}
            foreach ($table in $Model.Tables.Values) {
                $rows = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::OrdinalIgnoreCase)
                if ($table.Name -eq 'contact') { foreach ($id in $Contacts) { $rows[$id] = [pscustomobject]@{ Key = "$id@equipmentrental.example" } } }
                if ($table.Name -eq 'xrmt_rentalline') { $rows['line1'] = [pscustomobject]@{ Key = 'R-000001/1' } }
                $tables[$table.Name] = [pscustomobject]@{ Rows = $rows; Foreign = [int]$Foreign[$table.Name] }
            }
            [pscustomobject]@{ Tables = $tables; ForeignPairs = 0 }
        }
        function script:New-FakePlan([hashtable] $Removals) {
            $tables = [ordered]@{}
            foreach ($name in $Removals.Keys) { $tables[$name] = [pscustomobject]@{ Name = $name; Removals = [Collections.Generic.List[string]]::new([string[]]$Removals[$name]) } }
            [pscustomobject]@{ Tables = $tables; Disassociate = @() }
        }

        # A fake Dataverse that interprets the queries the check sends. Rows have Values (response shape) and Refs
        # (attribute -> referenced ID); a link matches when the referenced ID is inside the scope of its table. A rejected
        # query returns a Rejected marker rather than throwing: errors caught inside a mock still reach -ErrorVariable.
        function script:Get-FakeResponse([string] $Uri, [Collections.IDictionary] $Headers) {
            # Like Dataverse, FetchXML responses carry morerecords and the paging cookie only when Prefer asks for them.
            $annotations = -not $Fake.OmitAnnotations -and $Headers -and "$($Headers['Prefer'])" -like '*Microsoft.Dynamics.CRM.morerecords*Microsoft.Dynamics.CRM.fetchxmlpagingcookie*'
            $Fake.Requests.Add($Uri)
            if ($Uri -match "^EntityDefinitions\(LogicalName='(\w+)'\)/(OneToMany|ManyToMany)Relationships") {
                $list = if ($Fake.Relationships.ContainsKey("$($Matches[1])/$($Matches[2])")) { $Fake.Relationships["$($Matches[1])/$($Matches[2])"] } else { @() }
                return @{ value = @($list) } | ConvertTo-Json -Depth 6 -Compress
            }
            if ($Uri -match '^EntityDefinitions\?') {
                return @{ value = @($Fake.Entities.GetEnumerator() | ForEach-Object { @{ LogicalName = $_.Key; EntitySetName = $_.Value.Set; PrimaryIdAttribute = $_.Value.Id; TableType = $_.Value.Type } }) } | ConvertTo-Json -Depth 4 -Compress
            }
            if ($Uri -match '^(\w+)\?fetchXml=(.*)$') {
                $xml = [xml][uri]::UnescapeDataString($Matches[2])
                $entity = $xml.fetch.entity
                $links = @($entity.'link-entity')
                if ($links.Count -eq 1 -and $links[0].'link-type' -eq 'inner') {
                    $ids = @($entity.filter.condition.value)
                    $joined = @($Fake.Joined[$links[0].name] | Where-Object { $_[$entity.attribute.name] -in $ids })
                    $size = [int]$xml.fetch.count
                    $response = [ordered]@{ value = @($joined | Select-Object -First $size) }
                    if ($annotations) { $response['@Microsoft.Dynamics.CRM.morerecords'] = $joined.Count -gt $size }
                    return $response | ConvertTo-Json -Depth 4 -Compress
                }
                if ($entity.name -in $Fake.RejectJoin) { return [pscustomobject]@{ Rejected = '0x80040216 An unexpected error occurred.' } }
                $matched = foreach ($row in @($Fake.Rows[$entity.name])) {
                    $out = [ordered]@{}
                    foreach ($key in $row.Values.Keys) { $out[$key] = $row.Values[$key] }
                    $any = $false
                    foreach ($link in $links) {
                        $referenced = $row.Refs[$link.to]
                        if ($referenced -and $Fake.Scope[$link.name] -contains $referenced) { $out["$($link.alias).$($link.from)"] = $referenced; $any = $true }
                    }
                    if ($any) { $out }
                }
                $matched = @($matched)
                $size = [int]$xml.fetch.count
                $page = if ($xml.fetch.page) { [int]$xml.fetch.page } else { 1 }
                if ($page -gt 1) { $Fake.Cookies.Add([string]$xml.fetch.'paging-cookie') }
                $slice = @($matched | Select-Object -Skip (($page - 1) * $size) -First $size)
                $response = [ordered]@{ value = $slice }
                $more = $matched.Count -gt $page * $size
                if ($annotations) {
                    $response['@Microsoft.Dynamics.CRM.morerecords'] = $more
                    if ($more -and -not $Fake.OmitCookie) {
                        $response['@Microsoft.Dynamics.CRM.fetchxmlpagingcookie'] = "<cookie pagenumber=`"$($page + 1)`" pagingcookie=`"%253ccookie%2520page%253d%2522$page%2522%253e%253c%252fcookie%253e`" istracking=`"False`" />"
                    }
                }
                return $response | ConvertTo-Json -Depth 4 -Compress
            }
            if ($Uri -match "^(\w+)\?\`$select=.*PropertyName='(\w+)',PropertyValues=\[(.*)\]\)$") {
                $set = $Matches[1]; $attribute = $Matches[2]; $ids = @($Matches[3] -split ',' | ForEach-Object { $_.Trim("'") })
                $entity = ($Fake.Entities.GetEnumerator() | Where-Object { $_.Value.Set -eq $set }).Key
                if ($entity -in $Fake.RejectDirect) { return [pscustomobject]@{ Rejected = 'Direct query rejected.' } }
                return @{ value = @(foreach ($row in @($Fake.Rows[$entity])) { if ($row.Refs[$attribute] -in $ids) { $row.Values } }) } | ConvertTo-Json -Depth 4 -Compress
            }
            throw "Unexpected request $Uri"
        }
    }
    AfterAll { Remove-Item Function:\Invoke-DataverseRequest -ErrorAction SilentlyContinue }
    BeforeEach {
        $one = { param($Table, $Schema, $Entity, $Attribute, $Delete = 'Cascade') @{ SchemaName = $Schema; ReferencingEntity = $Entity; ReferencingAttribute = $Attribute; CascadeConfiguration = @{ Delete = $Delete; Assign = 'NoCascade' } } }
        $script:Fake = @{
            Requests = [Collections.Generic.List[string]]::new(); Cookies = [Collections.Generic.List[string]]::new(); RejectJoin = @(); RejectDirect = @(); OmitAnnotations = $false; OmitCookie = $false
            Entities = @{
                contact = @{ Set = 'contacts'; Id = 'contactid'; Type = 'Standard' }; xrmt_rental = @{ Set = 'xrmt_rentals'; Id = 'xrmt_rentalid'; Type = 'Standard' }
                xrmt_rentalline = @{ Set = 'xrmt_rentallines'; Id = 'xrmt_rentallineid'; Type = 'Standard' }; customeraddress = @{ Set = 'customeraddresses'; Id = 'customeraddressid'; Type = 'Standard' }
                post = @{ Set = 'posts'; Id = 'postid'; Type = 'Standard' }; deleteditemreference = @{ Set = 'deleteditemreferences'; Id = 'deleteditemreferenceid'; Type = 'Standard' }
                task = @{ Set = 'tasks'; Id = 'activityid'; Type = 'Standard' }; msdyn_pin = @{ Set = 'msdyn_pins'; Id = 'msdyn_pinid'; Type = 'Elastic' }
                postrole = @{ Set = 'postroles'; Id = 'postroleid'; Type = 'Standard' }; subscriptionmanuallytrackedobject = @{ Set = 'subscriptionmanuallytrackedobjects'; Id = 'subscriptionmanuallytrackedobjectid'; Type = 'Standard' }
                postcomment = @{ Set = 'postcomments'; Id = 'postcommentid'; Type = 'Standard' }; postlike = @{ Set = 'postlikes'; Id = 'postlikeid'; Type = 'Standard' }
            }
            Relationships = @{
                'contact/OneToMany'     = @(
                    (& $one contact 'Contact_CustomerAddress' customeraddress parentid)
                    (& $one contact 'contact_Posts' post regardingobjectid)
                    (& $one contact 'contact_DeletedItemReferences' deleteditemreference deletedobject 'NoCascade')
                    (& $one contact 'Contact_Tasks' task regardingobjectid 'RemoveLink')
                    (& $one contact 'contact_PostRoles' postrole regardingobjectid)
                    (& $one contact 'msdyn_pin_contact' msdyn_pin msdyn_contactid))
                'contact/ManyToMany'    = @(@{ SchemaName = 'contact_subscription_association'; IntersectEntityName = 'subscriptionmanuallytrackedobject'
                        Entity1LogicalName = 'subscription'; Entity1IntersectAttribute = 'subscriptionid'; Entity2LogicalName = 'contact'; Entity2IntersectAttribute = 'objectid' })
                'xrmt_rental/OneToMany' = @((& $one xrmt_rental 'xrmt_rentalline_rental' xrmt_rentalline xrmt_rentalid))
            }
            Scope = @{ contact = @('c1', 'c2'); xrmt_rental = @('r1') }
            Rows = @{
                customeraddress      = @(
                    @{ Values = [ordered]@{ customeraddressid = 'addr-own'; addressnumber = 1; _createdby_value = $Me; _modifiedby_value = $Me }; Refs = @{ parentid = 'c1' } }
                    @{ Values = [ordered]@{ customeraddressid = 'addr-kept'; addressnumber = 1; _createdby_value = $Other; _modifiedby_value = $Other }; Refs = @{ parentid = 'c2' } }
                    @{ Values = [ordered]@{ customeraddressid = 'addr-foreign'; addressnumber = 1; _createdby_value = $Other; _modifiedby_value = $Other }; Refs = @{ parentid = 'someone-else' } })
                post                 = @(@{ Values = [ordered]@{ postid = 'post-own'; source = 1; _createdonbehalfby_value = $Me; _regardingobjectid_value = 'c1' }; Refs = @{ regardingobjectid = 'c1' } })
                deleteditemreference = @(@{ Values = [ordered]@{ deleteditemreferenceid = 'bin-own'; _createdby_value = $Me }; Refs = @{ deletedobject = 'c1' } })
                task                 = @()
                msdyn_pin            = @()
                xrmt_rentalline      = @(@{ Values = [ordered]@{ xrmt_rentallineid = 'line1' }; Refs = @{ xrmt_rentalid = 'r1' } })
            }
            Joined = @{
                postrole                          = @(@{ contactid = 'c1'; 'ref.postroleid' = 'role-own'; 'post.source' = 1; 'post.createdonbehalfby' = $Me; 'post.regardingobjectid' = 'c1' })
                subscriptionmanuallytrackedobject = @()
            }
            Dependents = @{ postcomment = @(); postlike = @() }
        }
        $Fake.Rows['postcomment'] = @(); $Fake.Rows['postlike'] = @()
        Mock Invoke-ErWebApi -ModuleName EquipmentRental.Provisioning {
            $response = Get-FakeResponse $Uri $Headers
            if ($response -isnot [string]) { throw $response.Rejected }
            [pscustomobject]@{ Content = $response }
        }
        Mock Invoke-DataverseRequest -ModuleName EquipmentRental.Provisioning {
            $response = Get-FakeResponse $InputObject.Uri $InputObject['Headers']
            if ($response -is [string]) { [pscustomobject]@{ ContentId = $InputObject.ContentId; Content = $response; Error = $null } }
            else { [pscustomobject]@{ ContentId = $InputObject.ContentId; Content = $null; Error = $response.Rejected } }
        }
    }
    AfterEach { & $ProvisioningModule { $script:ReferencePageSize = 5000 } }

    It 'allows provisioning-owned dependents, ignores retained fixture rows and reports the strategy of every relationship' {
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1'); xrmt_rental = @('r1') }) -Live (New-FakeLive @('c1', 'c2')) -Settings $Settings
        $result.Failures | Should -BeNullOrEmpty
        $result.References | Should -BeNullOrEmpty
        "$($result.Allowed['customeraddress'])/$($result.Allowed['post'])/$($result.Allowed['deleteditemreference'])/$($result.Allowed['postrole'])" | Should -Be '1/1/1/1'
        $s = $result.Statistics
        "$($s.Relationships) = $($s.Scan) scan + $($s.Grouped) grouped + $($s.Joined) joined + $($s.Direct) direct" | Should -Be '8 = 1 scan + 4 grouped + 2 joined + 1 direct'
        @($result.Direct.ReferencingTable) | Should -Be @('msdyn_pin')
        @($Fake.Requests | Where-Object { $_ -like 'xrmt_rentallines*' }) | Should -BeNullOrEmpty -Because 'the scan read every rental line and found no foreign ones'
        @($Fake.Requests | Where-Object { $_ -like 'postcomments*' }).Count | Should -Be 1
    }

    It 'blocks foreign data and reports what the delete would do to it' {
        $Fake.Rows.customeraddress[0].Values._modifiedby_value = $Other
        $Fake.Rows.post[0].Values._createdonbehalfby_value = $Other
        $Fake.Rows.task = @(@{ Values = [ordered]@{ activityid = 'task-foreign' }; Refs = @{ regardingobjectid = 'c1' } })
        $Fake.Joined.postrole = @(@{ contactid = 'c1'; 'ref.postroleid' = 'role-mention'; 'post.source' = 2; 'post.createdonbehalfby' = $Other; 'post.regardingobjectid' = 'elsewhere' })
        $Fake.Joined.subscriptionmanuallytrackedobject = @(@{ contactid = 'c1'; 'ref.subscriptionmanuallytrackedobjectid' = 'tracked'; 'ref.subscriptionid' = 's' })
        $Fake.Rows.deleteditemreference[0].Values._createdby_value = $Other
        $Fake.Rows.msdyn_pin = @(@{ Values = [ordered]@{ msdyn_pinid = 'pin' }; Refs = @{ msdyn_contactid = 'c1' } })
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1', 'c2')) -Settings $Settings
        $result.Failures | Should -BeNullOrEmpty
        @($result.References | Sort-Object ReferencingId | ForEach-Object { "$($_.ReferencingId): $($_.Consequence)" }) | Should -Be @(
            'addr-own: deleted with the fixture row'
            'bin-own: left pointing at a deleted ID that is later reused'
            'pin: deleted with the fixture row'
            'post-own: deleted with the fixture row'
            'role-mention: deleted with the fixture row'
            'task-foreign: lookup cleared'
            'tracked: association removed')
        $result.Allowed.Count | Should -Be 0
    }

    It 'blocks comments and likes on allowed fixture-wall posts' {
        $Fake.Rows.postcomment = @(@{ Values = [ordered]@{ postcommentid = 'comment'; _postid_value = 'post-own' }; Refs = @{ postid = 'post-own' } })
        $Fake.Rows.postlike = @(@{ Values = [ordered]@{ postlikeid = 'like'; _postid_value = 'post-own' }; Refs = @{ postid = 'post-own' } })
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings
        @($result.References.ReferencingId | Sort-Object) | Should -Be @('comment', 'like')
    }

    It 'queries a sample table the scan found foreign rows in' {
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ xrmt_rental = @('r1') }) -Live (New-FakeLive @() @{ xrmt_rentalline = 1 }) -Settings $Settings
        $result.Statistics.Scan | Should -Be 0
        @($Fake.Requests | Where-Object { $_ -like 'xrmt_rentallines?fetchXml=*' }).Count | Should -Be 1
        $result.References | Should -BeNullOrEmpty -Because 'line1 is a fixture row'
    }

    It 'sends the same number of grouped queries for 2 and 600 removals, and joined queries per Read.ChunkSize IDs' {
        $small = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1', 'c2') }) -Live (New-FakeLive @('c1', 'c2')) -Settings $Settings
        $ids = @(1..600 | ForEach-Object { "c$_" })
        $Fake.Scope.contact = $ids
        $large = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = $ids }) -Live (New-FakeLive $ids) -Settings $Settings
        $large.Statistics.GroupedQueries | Should -Be $small.Statistics.GroupedQueries
        "$($small.Statistics.JoinedQueries)/$($large.Statistics.JoinedQueries)" | Should -Be '2/6' -Because 'two joined relationships, 250 IDs per query'
        "$($small.Statistics.DirectQueries)/$($large.Statistics.DirectQueries)" | Should -Be '1/3'
    }

    It 'falls back to per-relationship queries when Dataverse rejects a grouped query, and fails when those fail too' {
        $Fake.RejectJoin = @('customeraddress')
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings
        $result.Failures | Should -BeNullOrEmpty
        $result.Allowed['customeraddress'] | Should -Be 1
        @($result.Direct.ReferencingTable | Sort-Object) | Should -Be @('customeraddress', 'msdyn_pin')
        $Fake.RejectDirect = @('customeraddress')
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings
        @($result.Failures.Relationship) | Should -Be @('Contact_CustomerAddress')
    }

    It 'reads every page with the paging cookie' {
        & $ProvisioningModule { $script:ReferencePageSize = 1 }
        $Fake.Rows.customeraddress = @(1..3 | ForEach-Object { @{ Values = [ordered]@{ customeraddressid = "addr-$_"; addressnumber = $_; _createdby_value = $Me; _modifiedby_value = $Me }; Refs = @{ parentid = 'c1' } } })
        $Fake.Joined.postrole = @()
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings
        $result.Failures | Should -BeNullOrEmpty
        $result.Allowed['customeraddress'] | Should -Be 3
        $result.Statistics.Pages | Should -Be 2
        @($Fake.Cookies) | Should -Be @('<cookie page="1"></cookie>', '<cookie page="2"></cookie>')
    }

    It 'fails closed when <Case>' -ForEach @(
        @{ Case = 'more rows are reported without a paging cookie'; Setup = { & $ProvisioningModule { $script:ReferencePageSize = 1 }; $Fake.OmitCookie = $true }; Expected = '*no paging cookie*' }
        @{ Case = 'a full page does not say whether more rows exist'; Setup = { & $ProvisioningModule { $script:ReferencePageSize = 1 }; $Fake.OmitAnnotations = $true }; Expected = '*did not say whether more rows exist*' }
        @{ Case = 'a joined query has more rows than one page'; Setup = { & $ProvisioningModule { $script:ReferencePageSize = 1 }; $Fake.Rows.customeraddress = @(); $Fake.Rows.post = @(); $Fake.Rows.deleteditemreference = @()
                $Fake.Joined.postrole = @(1..2 | ForEach-Object { @{ contactid = 'c1'; 'ref.postroleid' = "role-$_"; 'post.source' = 1; 'post.createdonbehalfby' = $Me; 'post.regardingobjectid' = 'c1' } }) }; Expected = '*cannot be checked completely*' }
    ) {
        $Fake.Rows.customeraddress = @(1..2 | ForEach-Object { @{ Values = [ordered]@{ customeraddressid = "addr-$_"; addressnumber = $_; _createdby_value = $Me; _modifiedby_value = $Me }; Refs = @{ parentid = 'c1' } } })
        & $Setup
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings
        @($result.Failures.Message) -like $Expected | Should -Not -BeNullOrEmpty
    }

    It 'fails closed for a removal outside the reference scope' {
        $live = New-FakeLive @('c1')
        $live.Tables['contact'].Rows['c1'] = [pscustomobject]@{ Key = 'renamed@example.com' }
        $result = Find-EquipmentRentalForeignReference -Target $Target -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live $live -Settings $Settings
        @($result.Failures.Message) -like '*outside the reference scope*' | Should -Not -BeNullOrEmpty
    }

    It 'refuses to classify without a verified user ID' {
        $anonymous = [pscustomobject]@{ Url = $Target.Url; Connection = 'fake'; UserId = $null }
        { Find-EquipmentRentalForeignReference -Target $anonymous -Model $Model -Plan (New-FakePlan @{ contact = @('c1') }) -Live (New-FakeLive @('c1')) -Settings $Settings } | Should -Throw '*verified user ID*'
    }
}

Describe 'Fixture stamp' {
    BeforeAll {
        $script:Expected = New-EquipmentRentalFixtureStamp -Dataset minimal -Status complete -GeneratorVersion 1 -ManifestSha256 'abc' -SolutionVersion '1.0.0.0' -RunId 'r' -Operation publish -StartedOn 's'
        function script:Stamp([hashtable] $Change) {
            $stamp = ConvertTo-Json $Expected -Compress | ConvertFrom-EquipmentRentalJson
            foreach ($key in $Change.Keys) { $stamp[$key] = $Change[$key] }
            $stamp
        }
    }

    It 'is current only when complete for the same dataset, generator, manifest and solution' {
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ runId = 'another run'; completedOn = 'x' }) $Expected | Should -BeTrue
        Test-EquipmentRentalFixtureStampCurrent $null $Expected | Should -BeFalse
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ status = 'incomplete' }) $Expected | Should -BeFalse
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ status = 'removing' }) $Expected | Should -BeFalse
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ dataset = 'demo' }) $Expected | Should -BeFalse
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ manifestSha256 = 'def' }) $Expected | Should -BeFalse
        Test-EquipmentRentalFixtureStampCurrent (Stamp @{ solutionVersion = '1.0.0.1' }) $Expected | Should -BeFalse
    }

    It 'hashes the committed manifest bytes' {
        Get-EquipmentRentalManifestHash (Join-Path $Sample 'data\manifests\minimal.json') | Should -Match '^[0-9a-f]{64}$'
    }
}

Describe 'Manifest verification' {
    BeforeAll {
        $script:Verified = Get-ConvergedPlan
    }

    It 'matches the committed manifest, including calculated column sums' {
        Compare-EquipmentRentalManifest -Manifest $Manifest -Live $Verified.Live.Aggregates | Should -BeNullOrEmpty
        $Verified.Live.Aggregates.aggregates['xrmt_rentalline']['lineTotal'] | Should -Be ([decimal]::Parse('53622.96', [Globalization.CultureInfo]::InvariantCulture))
    }

    It 'reports differences in both directions' {
        $live = Get-ConvergedPlan { param($rows) $rows['xrmt_rentalline'][0]['xrmt_linetotal'] += 1 }
        Compare-EquipmentRentalManifest -Manifest $Manifest -Live $live.Live.Aggregates | Should -Be @('aggregates.xrmt_rentalline.lineTotal expected 53622.96, found 53623.96')
        $live = Get-ConvergedPlan { param($rows) $rows['xrmt_rental'].RemoveAt(0) }
        $differences = Compare-EquipmentRentalManifest -Manifest $Manifest -Live $live.Live.Aggregates
        $differences | Should -Contain 'tables.xrmt_rental.rows expected 25, found 24'
        $empty = New-Live @{} @() $MinimalIndex
        Compare-EquipmentRentalManifest -Manifest $Manifest -Live $empty.Aggregates | Should -Contain 'tables.account.rows expected 5, found <none>'
    }
}

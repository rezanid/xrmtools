#Requires -Version 7.5
<#
    Equipment Rental deterministic data generator.

    Produces one NDJSON file per table plus a verification manifest for a named dataset. Generation is
    offline, streaming and reproducible:

      * Record IDs are UUIDv5 (RFC 9562) values derived from "<table>:<natural key>" in a fixed namespace.
      * Random values come from a SHA-256 counter stream seeded by "<seed>", "<table>:<index>", so every
        generated record is independently reproducible and identical on every machine and .NET version.
      * Records are written as they are produced. Memory is bounded by the reference pools (categories,
        locations, tags, accounts, contacts, equipment), never by the number of rentals or rental lines.

    Output rows use the Dataverse Web API column names. Lookups use the Web API read shape
    (_<column>_value, plus the lookuplogicalname annotation for polymorphic lookups) so that provisioning can
    translate them to @odata.bind once navigation property names are known, and read-only tests can compare
    live rows with generated rows directly.
#>
Set-StrictMode -Version 3.0

if (-not [BitConverter]::IsLittleEndian) {
    throw 'The Equipment Rental generator requires a little-endian platform.'
}

#region Deterministic primitives

class ErId {
    static [byte[]] ToBigEndian([guid] $value) {
        $bytes = $value.ToByteArray()
        [Array]::Reverse($bytes, 0, 4)
        [Array]::Reverse($bytes, 4, 2)
        [Array]::Reverse($bytes, 6, 2)
        return $bytes
    }

    # RFC 9562 section 5.5: SHA-1 over namespace (network byte order) followed by the UTF-8 name.
    static [guid] Create([byte[]] $namespaceBigEndian, [string] $name) {
        $nameBytes = [Text.Encoding]::UTF8.GetBytes($name)
        $buffer = [byte[]]::new(16 + $nameBytes.Length)
        [Array]::Copy($namespaceBigEndian, $buffer, 16)
        [Array]::Copy($nameBytes, 0, $buffer, 16, $nameBytes.Length)
        $hash = [Security.Cryptography.SHA1]::HashData($buffer)
        $bytes = [byte[]]::new(16)
        [Array]::Copy($hash, $bytes, 16)
        $bytes[6] = [byte](($bytes[6] -band 0x0F) -bor 0x50)
        $bytes[8] = [byte](($bytes[8] -band 0x3F) -bor 0x80)
        [Array]::Reverse($bytes, 0, 4)
        [Array]::Reverse($bytes, 4, 2)
        [Array]::Reverse($bytes, 6, 2)
        return [guid]::new($bytes)
    }
}

# A portable random stream: SHA-256("<seed>\n<stream>\n" + little-endian counter), consumed 4 bytes at a time.
# System.Random is deliberately not used; its seeded sequence is not guaranteed across .NET versions.
class ErRandom {
    hidden [byte[]] $Buffer
    hidden [int] $PrefixLength
    hidden [uint32[]] $Words
    hidden [int] $Offset
    hidden [uint32] $Counter

    ErRandom([string] $seed, [string] $stream) {
        $prefix = [Text.Encoding]::UTF8.GetBytes("$seed`n$stream`n")
        $this.Buffer = [byte[]]::new($prefix.Length + 4)
        [Array]::Copy($prefix, $this.Buffer, $prefix.Length)
        $this.PrefixLength = $prefix.Length
        $this.Words = [uint32[]]::new(8)
        $this.Offset = 8
    }

    # Each block is SHA-256 over the prefix and a little-endian counter, read as eight little-endian uint32 words.
    hidden [void] Refill() {
        $value = $this.Counter
        $index = $this.PrefixLength
        $this.Buffer[$index] = [byte]($value -band 0xFF)
        $this.Buffer[$index + 1] = [byte](($value -shr 8) -band 0xFF)
        $this.Buffer[$index + 2] = [byte](($value -shr 16) -band 0xFF)
        $this.Buffer[$index + 3] = [byte](($value -shr 24) -band 0xFF)
        [Buffer]::BlockCopy([Security.Cryptography.SHA256]::HashData($this.Buffer), 0, $this.Words, 0, 32)
        $this.Counter++
        $this.Offset = 0
    }

    # The draw methods repeat two lines on purpose: PowerShell method calls dominate the cost of this hot path.
    [uint32] NextUInt32() {
        if ($this.Offset -ge 8) { $this.Refill() }
        return $this.Words[$this.Offset++]
    }

    # Uniform in [0, maxExclusive). Modulo bias is below 2^-20 for every pool used here and is deterministic.
    [int] Next([int] $maxExclusive) {
        if ($this.Offset -ge 8) { $this.Refill() }
        return [int]($this.Words[$this.Offset++] % [uint32]$maxExclusive)
    }

    [int] Between([int] $minimum, [int] $maximumInclusive) {
        if ($this.Offset -ge 8) { $this.Refill() }
        return $minimum + [int]($this.Words[$this.Offset++] % [uint32]($maximumInclusive - $minimum + 1))
    }

    [bool] Percent([int] $percent) {
        if ($this.Offset -ge 8) { $this.Refill() }
        return ($this.Words[$this.Offset++] % 100) -lt $percent
    }
    [object] Weighted([object[]] $values, [int[]] $weights) {
        $total = 0
        foreach ($weight in $weights) { $total += $weight }
        $roll = $this.Next($total)
        for ($i = 0; $i -lt $values.Length; $i++) {
            $roll -= $weights[$i]
            if ($roll -lt 0) { return $values[$i] }
        }
        return $values[$values.Length - 1]
    }
}

#endregion

#region Schema

$script:Invariant = [Globalization.CultureInfo]::InvariantCulture
$script:ExampleDomain = 'equipmentrental.example'
$script:NamespaceName = 'https://github.com/rezanid/xrmtools/samples/EquipmentRental'
$script:UrlNamespace = [guid]'6ba7b811-9dad-11d1-80b4-00c04fd430c8'
$script:Namespace = [ErId]::Create([ErId]::ToBigEndian($script:UrlNamespace), $script:NamespaceName)
$script:NamespaceBytes = [ErId]::ToBigEndian($script:Namespace)
$script:DefaultDataDirectory = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\data'))
$script:CoreKeyCache = $null

$script:Choices = @{
    conditiongrade = [ordered]@{ 'New' = 128810000; 'Excellent' = 128810001; 'Good' = 128810002; 'Fair' = 128810003; 'Damaged' = 128810009 }
    locationtype   = [ordered]@{ 'Depot' = 128810000; 'Warehouse' = 128810001; 'Partner yard' = 128810005 }
    requirements   = [ordered]@{ 'Operator licence' = 128810000; 'Outdoor only' = 128810001; 'Requires power' = 128810002; 'Heavy transport' = 128810003 }
    channel        = [ordered]@{ 'Web' = 128810000; 'Phone' = 128810001; 'Walk-in' = 128810002; 'Partner' = 128810003 }
    customertier   = [ordered]@{ 'Bronze' = 128810000; 'Silver' = 128810001; 'Gold' = 128810002 }
}

# Status label -> (statecode, statuscode). Custom status reason values are proposals until the schema exists.
$script:Statuses = @{
    Default        = [ordered]@{ 'Active' = @(0, 1); 'Inactive' = @(1, 2) }
    xrmt_equipment = [ordered]@{ 'Available' = @(0, 1); 'On rent' = @(0, 128810000); 'In maintenance' = @(0, 128810001); 'Retired' = @(1, 2) }
    xrmt_rental    = [ordered]@{ 'Draft' = @(0, 1); 'Reserved' = @(0, 128810000); 'On rent' = @(0, 128810001); 'Returned' = @(1, 2); 'Cancelled' = @(1, 128810002) }
}

function script:Col {
    param([string] $Name, [string] $Type, [hashtable] $Options = @{})
    $column = [ordered]@{
        Name = $Name; Type = $Type; Max = 0; Target = $null; Targets = $null; Choice = $null; Format = $null
        Required = $false; Computed = $false; Property = $Name; Annotation = $null
    }
    foreach ($key in $Options.Keys) { $column[$key] = $Options[$key] }
    if ($Type -in 'lookup', 'customer') { $column.Property = "_$($Name)_value" }
    if ($Type -eq 'customer') { $column.Annotation = "_$($Name)_value@Microsoft.Dynamics.CRM.lookuplogicalname" }
    [pscustomobject]$column
}

function script:Table {
    param([string] $Name, [string] $EntitySet, [string] $Key, [string] $Status, [object[]] $Columns)
    [pscustomobject]@{
        Name = $Name; EntitySet = $EntitySet; Id = $Columns[0].Name; Key = $Key; Status = $Status
        Columns = $Columns; File = "$Name.ndjson"
    }
}

$script:SystemColumns = { @(
        (Col statecode int)
        (Col statuscode int)
        (Col overriddencreatedon datetime)
    ) }

$script:Tables = [ordered]@{
    xrmt_equipmentcategory = Table xrmt_equipmentcategory xrmt_equipmentcategories xrmt_code Default (@(
            (Col xrmt_equipmentcategoryid id)
            (Col xrmt_name text @{ Max = 100; Required = $true })
            (Col xrmt_code text @{ Max = 20; Required = $true })
            (Col xrmt_parentcategoryid lookup @{ Target = 'xrmt_equipmentcategory' })
            (Col xrmt_defaultdailyrate money)
            (Col xrmt_description text @{ Max = 4000 })
        ) + (& $script:SystemColumns))
    xrmt_location          = Table xrmt_location xrmt_locations xrmt_code Default (@(
            (Col xrmt_locationid id)
            (Col xrmt_name text @{ Max = 100; Required = $true })
            (Col xrmt_code text @{ Max = 10; Required = $true })
            (Col xrmt_locationtype choice @{ Choice = 'locationtype'; Required = $true })
            (Col xrmt_timezonecode int)
            (Col xrmt_latitude decimal @{ Format = '0.000000' })
            (Col xrmt_longitude decimal @{ Format = '0.000000' })
            (Col xrmt_capacity int)
            (Col xrmt_email text @{ Max = 100 })
            (Col xrmt_website text @{ Max = 200 })
        ) + (& $script:SystemColumns))
    xrmt_tag               = Table xrmt_tag xrmt_tags xrmt_name Default (@(
            (Col xrmt_tagid id)
            (Col xrmt_name text @{ Max = 50; Required = $true })
            (Col xrmt_color text @{ Max = 7 })
        ) + (& $script:SystemColumns))
    account                = Table account accounts accountnumber Default (@(
            (Col accountid id)
            (Col name text @{ Max = 160; Required = $true })
            (Col accountnumber text @{ Max = 20; Required = $true })
            (Col xrmt_customertier choice @{ Choice = 'customertier' })
            (Col xrmt_region text @{ Max = 100 })
            (Col telephone1 text @{ Max = 50 })
            (Col emailaddress1 text @{ Max = 100 })
            (Col primarycontactid lookup @{ Target = 'contact' })
        ) + (& $script:SystemColumns))
    contact                = Table contact contacts emailaddress1 Default (@(
            (Col contactid id)
            (Col firstname text @{ Max = 50; Required = $true })
            (Col lastname text @{ Max = 50; Required = $true })
            (Col emailaddress1 text @{ Max = 100; Required = $true })
            (Col jobtitle text @{ Max = 100 })
            (Col telephone1 text @{ Max = 50 })
            (Col parentcustomerid customer @{ Targets = @('account', 'contact') })
        ) + (& $script:SystemColumns))
    xrmt_equipment         = Table xrmt_equipment xrmt_equipments xrmt_assettag xrmt_equipment (@(
            (Col xrmt_equipmentid id)
            (Col xrmt_name text @{ Max = 200; Required = $true })
            (Col xrmt_assettag text @{ Max = 20; Required = $true })
            (Col xrmt_serialnumber text @{ Max = 50 })
            (Col xrmt_categoryid lookup @{ Target = 'xrmt_equipmentcategory'; Required = $true })
            (Col xrmt_homelocationid lookup @{ Target = 'xrmt_location' })
            (Col xrmt_condition choice @{ Choice = 'conditiongrade'; Required = $true })
            (Col xrmt_requirements multichoice @{ Choice = 'requirements' })
            (Col xrmt_purchasedate date)
            (Col xrmt_nextserviceon datetime)
            (Col xrmt_purchaseprice money)
            (Col xrmt_dailyrate money @{ Required = $true })
            (Col xrmt_weightkg decimal @{ Format = '0.00' })
            (Col xrmt_meterhours int)
            (Col xrmt_isserialized bool)
        ) + (& $script:SystemColumns))
    xrmt_equipment_tag     = [pscustomobject]@{
        Name = 'xrmt_equipment_tag'; EntitySet = 'xrmt_equipment_tag'; Id = $null; Key = $null; Status = $null
        File = 'xrmt_equipment_tag.ndjson'
        Columns = @(
            (Col xrmt_equipmentid ref @{ Target = 'xrmt_equipment' })
            (Col xrmt_tagid ref @{ Target = 'xrmt_tag' })
        )
    }
    xrmt_rental            = Table xrmt_rental xrmt_rentals xrmt_rentalnumber xrmt_rental (@(
            (Col xrmt_rentalid id)
            (Col xrmt_rentalnumber text @{ Max = 20; Required = $true })
            (Col xrmt_customerid customer @{ Targets = @('account', 'contact'); Required = $true })
            (Col xrmt_sitecontactid lookup @{ Target = 'contact' })
            (Col xrmt_pickuplocationid lookup @{ Target = 'xrmt_location'; Required = $true })
            (Col xrmt_returnlocationid lookup @{ Target = 'xrmt_location' })
            (Col xrmt_pickupon datetime @{ Required = $true })
            (Col xrmt_dueon datetime @{ Required = $true })
            (Col xrmt_returnedon datetime)
            (Col xrmt_channel choice @{ Choice = 'channel' })
            (Col xrmt_totalamount money @{ Computed = $true })
            (Col xrmt_depositpaid bool)
            (Col xrmt_notes text @{ Max = 10000 })
        ) + (& $script:SystemColumns))
    xrmt_rentalline        = Table xrmt_rentalline xrmt_rentallines xrmt_name Default (@(
            (Col xrmt_rentallineid id)
            (Col xrmt_name text @{ Max = 100; Required = $true; Computed = $true })
            (Col xrmt_rentalid lookup @{ Target = 'xrmt_rental'; Required = $true; Computed = $true })
            (Col xrmt_linenumber int @{ Required = $true; Computed = $true })
            (Col xrmt_equipmentid lookup @{ Target = 'xrmt_equipment'; Required = $true })
            (Col xrmt_quantity int @{ Required = $true })
            (Col xrmt_dailyrate money @{ Required = $true })
            (Col xrmt_returncondition choice @{ Choice = 'conditiongrade' })
        ) + (& $script:SystemColumns))
}

# Natural keys of generated records. Core keys are listed in data/core and are deliberately different.
$script:GeneratedKeyPatterns = @{
    xrmt_equipmentcategory = '^CAT-G\d{3}$'
    xrmt_location          = '^LOC-G\d{3}$'
    account                = '^ER-A\d{5}$'
    contact                = "^c\d{5}@$([regex]::Escape($script:ExampleDomain))$"
    xrmt_equipment         = '^EQ-G\d{5}$'
    xrmt_rental            = '^R-\d{6}$'
}

#endregion

#region Word lists (versioned with the generator; changing them changes the manifests)

$script:Words = @{
    CategoryNames = @('Compactors', 'Generators', 'Light towers', 'Pumps', 'Trenchers', 'Dumpers', 'Rollers', 'Breakers',
        'Concrete saws', 'Heaters', 'Welders', 'Compressors', 'Telehandlers', 'Boom lifts', 'Forklifts', 'Mixers',
        'Skid steers', 'Chippers', 'Pressure washers', 'Scaffolding', 'Fencing', 'Site cabins', 'Dehumidifiers', 'Floor sanders')
    EquipmentNouns = @('Compactor', 'Generator', 'Light tower', 'Pump', 'Trencher', 'Dumper', 'Roller', 'Breaker',
        'Concrete saw', 'Heater', 'Welder', 'Compressor', 'Telehandler', 'Boom lift', 'Forklift', 'Mixer',
        'Plate compactor', 'Skid steer', 'Chipper', 'Pressure washer')
    ModelLetters = @('A', 'B', 'C', 'D', 'E', 'H', 'K', 'M', 'R', 'S', 'T', 'X')
    Cities = @(
        @('Amsterdam', 110, '52.367600', '4.904100'), @('Berlin', 110, '52.520000', '13.405000'),
        @('Paris', 105, '48.856600', '2.352200'), @('London', 85, '51.507400', '-0.127800'),
        @('Prague', 95, '50.075500', '14.437800'), @('Athens', 130, '37.983800', '23.727500'),
        @('Helsinki', 125, '60.169900', '24.938400'), @('Chicago', 20, '41.878100', '-87.629800'),
        @('Denver', 10, '39.739200', '-104.990300'), @('Seattle', 4, '47.606200', '-122.332100'),
        @('Boston', 35, '42.360100', '-71.058900'), @('Singapore', 215, '1.352100', '103.819800'),
        @('Sydney', 255, '-33.868800', '151.209300'), @('Mumbai', 190, '19.076000', '72.877700'),
        @('São Paulo', 65, '-23.550500', '-46.633300'))
    TagNames = @('Compact', 'Tracked', 'Wheeled', 'Petrol', 'Battery', 'Hybrid', 'Low noise', 'Indoor', 'Outdoor',
        'Lifting', 'Cutting', 'Compaction', 'Heating', 'Lighting', 'Pumping', 'Welding', 'Trailer', 'Remote', 'GPS',
        'Eco', 'Premium', 'Budget', 'Seasonal', 'Certified', 'Inspection due', 'New arrival', 'Bestseller', 'Rental-ready')
    Colors = @('#0969DA', '#1A7F37', '#9A6700', '#BC4C00', '#8250DF', '#BF3989', '#57606A', '#CF222E')
    CompanyPrefixes = @('Alder', 'Birch', 'Cedar', 'Delta', 'Ember', 'Fjord', 'Granite', 'Harbor', 'Iron', 'Juniper', 'Keystone',
        'Lumen', 'Meridian', 'Nordic', 'Oak', 'Pioneer', 'Quarry', 'Ridge', 'Summit', 'Tundra', 'Union', 'Vertex', 'Willow', 'Zenith')
    CompanySuffixes = @('Construction', 'Builders', 'Civil Works', 'Infrastructure', 'Developments', 'Contractors',
        'Engineering', 'Landscaping', 'Events', 'Utilities')
    Regions = @('Europe', 'North America', 'Asia Pacific', 'Middle East', 'Latin America')
    FirstNames = @('Anna', 'Lars', 'Sofia', 'Mateo', 'Aiko', 'Omar', 'Chloé', 'Jürgen', 'Priya', 'Wei', 'Fatima', 'Liam',
        'Noa', 'Søren', 'Elena', 'Kenji', 'Amara', 'Diego', 'Ingrid', 'Tomás')
    LastNames = @('Jansen', 'Nielsen', 'García', 'Rossi', 'Sato', 'Haddad', 'Dubois', 'Schäfer', 'Patel', 'Chen',
        'Kowalski', 'Murphy', 'Cohen', 'Lindqvist', 'Popescu', 'Nakamura', 'Okafor', 'Fernández', 'Berg', 'Silva')
    JobTitles = @('Site manager', 'Project manager', 'Foreman', 'Procurement', 'Fleet coordinator', 'Event planner')
    Notes = @('Customer will collect.', 'Deliver to site gate B.', 'Call the site contact before delivery.',
        'Requires a site induction.', 'Weekend hire.', 'Fuel included.')
}

#endregion

#region Output

class ErTableWriter {
    [string] $Path
    [long] $Count
    hidden [string[]] $Names
    hidden [string[]] $Prefixes
    hidden [string[]] $AnnotationPrefixes
    hidden [int[]] $Kinds
    hidden [int[]] $Lengths
    hidden [string[]] $Formats
    hidden [string[]] $Parts
    hidden [IO.StreamWriter] $Writer
    hidden [Globalization.CultureInfo] $Culture

    static [string[]] $KindNames = @('id', 'ref', 'lookup', 'customer', 'text', 'int', 'choice', 'multichoice', 'money', 'decimal', 'bool', 'date', 'datetime')

    # Rows are assembled as strings from precomputed, escaped property prefixes. Every PowerShell call into .NET
    # costs about a microsecond, so the writer makes at most one call per value and one per row. Text is escaped
    # with JsonEncodedText, which uses the same default JavaScriptEncoder as Utf8JsonWriter.
    ErTableWriter([string] $path, [object[]] $columns) {
        $this.Path = $path
        $size = $columns.Length
        $this.Names = [string[]]::new($size)
        $this.Prefixes = [string[]]::new($size)
        $this.AnnotationPrefixes = [string[]]::new($size)
        $this.Kinds = [int[]]::new($size)
        $this.Lengths = [int[]]::new($size)
        $this.Formats = [string[]]::new($size)
        $this.Parts = [string[]]::new($size)
        for ($i = 0; $i -lt $size; $i++) {
            $column = $columns[$i]
            $kind = [Array]::IndexOf([ErTableWriter]::KindNames, [string]$column.Type)
            if ($kind -lt 0) { throw "Unsupported column type '$($column.Type)'." }
            $separator = if ($i -eq 0) { '{' } else { ',' }
            $this.Names[$i] = $column.Name
            $this.Prefixes[$i] = $separator + '"' + [Text.Json.JsonEncodedText]::Encode([string]$column.Property).ToString() + '":'
            if ($column.Annotation) { $this.AnnotationPrefixes[$i] = ',"' + [Text.Json.JsonEncodedText]::Encode([string]$column.Annotation).ToString() + '":' }
            $this.Kinds[$i] = $kind
            $this.Lengths[$i] = $column.Max
            $this.Formats[$i] = if ($kind -eq 8) { '0.00' } else { $column.Format }
        }
        $this.Culture = [Globalization.CultureInfo]::InvariantCulture
        $this.Writer = [IO.StreamWriter]::new($path, $false, [Text.UTF8Encoding]::new($false), 65536)
    }

    [void] Write([hashtable] $record) {
        $segments = $this.Parts
        $size = $this.Kinds.Length
        for ($i = 0; $i -lt $size; $i++) {
            $value = $record[$this.Names[$i]]
            $kind = $this.Kinds[$i]
            if ($null -eq $value) {
                $segments[$i] = if ($kind -eq 3) { $this.Prefixes[$i] + 'null' + $this.AnnotationPrefixes[$i] + 'null' } else { $this.Prefixes[$i] + 'null' }
            }
            elseif ($kind -le 2) { $segments[$i] = $this.Prefixes[$i] + '"' + $value + '"' }
            elseif ($kind -eq 4) {
                if ($value.Length -gt $this.Lengths[$i]) {
                    throw "Value for $($this.Names[$i]) is $($value.Length) characters; the maximum is $($this.Lengths[$i])."
                }
                $segments[$i] = $this.Prefixes[$i] + '"' + [Text.Json.JsonEncodedText]::Encode([string]$value).ToString() + '"'
            }
            elseif ($kind -le 6) {
                if ($kind -eq 3) {
                    $segments[$i] = $this.Prefixes[$i] + '"' + $value[1] + '"' + $this.AnnotationPrefixes[$i] + '"' + $value[0] + '"'
                }
                else { $segments[$i] = $this.Prefixes[$i] + ([int]$value).ToString($this.Culture) }
            }
            elseif ($kind -le 9) {
                if ($kind -eq 7) { $segments[$i] = $this.Prefixes[$i] + '"' + [Text.Json.JsonEncodedText]::Encode([string]$value).ToString() + '"' }
                else { $segments[$i] = $this.Prefixes[$i] + ([decimal]$value).ToString($this.Formats[$i], $this.Culture) }
            }
            elseif ($kind -eq 12) { $segments[$i] = $this.Prefixes[$i] + '"' + ([datetime]$value).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", $this.Culture) + '"' }
            elseif ($kind -eq 10) { $segments[$i] = $this.Prefixes[$i] + $(if ($value) { 'true' } else { 'false' }) }
            else { $segments[$i] = $this.Prefixes[$i] + '"' + ([datetime]$value).ToString('yyyy-MM-dd', $this.Culture) + '"' }
        }
        $this.Writer.Write((-join $segments) + "}`n")
        $this.Count++
    }

    [void] Close() {
        $this.Writer.Dispose()
    }
}
class ErStatistics {
    [hashtable] $Counters = @{}
    [hashtable] $Sums = @{}
    [hashtable] $Minimums = @{}
    [hashtable] $Maximums = @{}

    [void] Increment([string] $name) { $this.Counters[$name] = 1 + [long]$this.Counters[$name] }
    [void] Add([string] $name, [decimal] $value) { $this.Sums[$name] = $value + [decimal]$this.Sums[$name] }
    [void] Range([string] $name, [datetime] $value) {
        if (-not $this.Minimums.ContainsKey($name) -or $value -lt $this.Minimums[$name]) { $this.Minimums[$name] = $value }
        if (-not $this.Maximums.ContainsKey($name) -or $value -gt $this.Maximums[$name]) { $this.Maximums[$name] = $value }
    }
}

#endregion

#region Configuration and core data

function Get-EquipmentRentalConfiguration {
    <#
    .SYNOPSIS
        Reads data/datasets.json: generator version, seed, as-of instant and per-table dataset totals.
    #>
    [CmdletBinding()]
    param([string] $DataDirectory = $script:DefaultDataDirectory)

    $raw = Get-Content -Raw -LiteralPath (Join-Path $DataDirectory 'datasets.json') | ConvertFrom-Json -AsHashtable -DateKind String
    [pscustomobject]@{
        GeneratorVersion = [int]$raw.generatorVersion
        Seed             = [string]$raw.seed
        AsOf             = ConvertTo-ErDateTime $raw.asOf 'asOf'
        Datasets         = $raw.datasets
        DataDirectory    = [IO.Path]::GetFullPath($DataDirectory)
    }
}

function script:ConvertTo-ErDateTime([string] $Value, [string] $Context) {
    $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
    $result = [datetime]::MinValue
    if (-not [datetime]::TryParseExact($Value, "yyyy-MM-dd'T'HH:mm:ss'Z'", $script:Invariant, $styles, [ref]$result)) {
        throw "$Context must be an ISO 8601 UTC timestamp such as 2025-03-28T10:30:00Z; found '$Value'."
    }
    $result
}

function script:ConvertTo-ErDate([string] $Value, [string] $Context) {
    $styles = [Globalization.DateTimeStyles]::AssumeUniversal -bor [Globalization.DateTimeStyles]::AdjustToUniversal
    $result = [datetime]::MinValue
    if (-not [datetime]::TryParseExact($Value, 'yyyy-MM-dd', $script:Invariant, $styles, [ref]$result)) {
        throw "$Context must be a date such as 2024-02-29; found '$Value'."
    }
    $result
}

function script:ConvertTo-ErDecimal([object] $Value, [string] $Context) {
    if ($Value -is [string]) { return [decimal]::Parse($Value, [Globalization.NumberStyles]::Number, $script:Invariant) }
    if ($Value -is [double]) { return [decimal]::Parse($Value.ToString('R', $script:Invariant), [Globalization.NumberStyles]::Float, $script:Invariant) }
    if ($Value -is [long] -or $Value -is [int] -or $Value -is [decimal]) { return [decimal]$Value }
    throw "$Context must be a number; found '$Value'."
}

function script:Resolve-ErChoice([pscustomobject] $Column, [object] $Value, [string] $Context) {
    $map = $script:Choices[$Column.Choice]
    if ($Value -is [string]) {
        if (-not $map.Contains($Value)) { throw "$Context has unknown $($Column.Choice) label '$Value'. Valid labels: $($map.Keys -join ', ')." }
        return [int]$map[$Value]
    }
    throw "$Context must be a choice label; found '$Value'."
}

function script:Resolve-ErStatus([pscustomobject] $Table, [object] $Label, [string] $Context) {
    $map = $script:Statuses[$Table.Status]
    if ($null -eq $Label) { $Label = @($map.Keys)[0] }
    if (-not $map.Contains($Label)) { throw "$Context has unknown status '$Label'. Valid statuses: $($map.Keys -join ', ')." }
    , $map[$Label]
}

function New-EquipmentRentalId {
    <#
    .SYNOPSIS
        Returns the deterministic record ID (UUIDv5) of an Equipment Rental record from its table and natural key.
    #>
    [CmdletBinding()]
    [OutputType([guid])]
    param(
        [Parameter(Mandatory, Position = 0)][string] $Table,
        [Parameter(Mandatory, Position = 1)][string] $Key
    )
    [ErId]::Create($script:NamespaceBytes, "${Table}:$Key")
}

function script:Import-ErCore {
    param([pscustomobject] $Configuration)

    $directory = Join-Path $Configuration.DataDirectory 'core'
    $sources = @{}
    $keys = @{}
    foreach ($name in 'xrmt_equipmentcategory', 'xrmt_location', 'xrmt_tag', 'account', 'contact', 'xrmt_equipment', 'xrmt_rental') {
        $table = $script:Tables[$name]
        $items = @(Get-Content -Raw -LiteralPath (Join-Path $directory "$name.json") | ConvertFrom-Json -AsHashtable -DateKind String -NoEnumerate)
        if ($items.Count -eq 1 -and $items[0] -is [Collections.IList]) { $items = @($items[0]) }
        $set = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($item in $items) {
            $key = $item[$table.Key]
            if ([string]::IsNullOrEmpty($key)) { throw "A core $name record has no $($table.Key)." }
            if (-not $set.Add($key)) { throw "Core $name key '$key' is duplicated; Dataverse alternate keys are case-insensitive." }
        }
        $sources[$name] = $items
        $keys[$name] = $set
    }
    foreach ($tag in $sources['xrmt_tag']) {
        if ($script:Words.TagNames -contains $tag['xrmt_name']) { throw "Core tag '$($tag['xrmt_name'])' collides with a generated tag name." }
    }

    $core = [ordered]@{ KeySets = $keys }
    foreach ($name in $sources.Keys) {
        $table = $script:Tables[$name]
        $extra = @('$isolated', 'status', 'createdon')
        if ($name -eq 'xrmt_equipment') { $extra += 'tags' }
        if ($name -eq 'xrmt_rental') { $extra += 'lines' }
        $records = [Collections.Generic.List[object]]::new()
        foreach ($item in $sources[$name]) {
            $context = "Core $name '$($item[$table.Key])'"
            $record = ConvertFrom-ErCoreRecord $table $item $keys $extra $context
            $record[$table.Id] = New-EquipmentRentalId $name $item[$table.Key]
            $state = Resolve-ErStatus $table $item['status'] $context
            $record['statecode'] = $state[0]
            $record['statuscode'] = $state[1]
            $records.Add([pscustomobject]@{
                    Key      = [string]$item[$table.Key]
                    Record   = $record
                    Source   = $item
                    Status   = if ($item['status']) { [string]$item['status'] } else { @($script:Statuses[$table.Status].Keys)[0] }
                    Isolated = [bool]$item['$isolated']
                })
        }
        $core[$name] = $records
    }
    $core
}

function script:ConvertFrom-ErCoreRecord {
    param([pscustomobject] $Table, [hashtable] $Source, [hashtable] $CoreKeys, [string[]] $Extra, [string] $Context)

    $columnNames = $Table.Columns.Name
    foreach ($key in $Source.Keys) {
        if ($key -notin $Extra -and $key -notin $columnNames) { throw "$Context has unknown column '$key'." }
    }
    $record = @{}
    foreach ($column in $Table.Columns) {
        if ($column.Type -eq 'id' -or $column.Name -in 'statecode', 'statuscode', 'overriddencreatedon') { continue }
        $present = $Source.ContainsKey($column.Name)
        if ($column.Computed) {
            if ($present) { throw "$Context must not set $($column.Name); the generator computes it." }
            continue
        }
        $value = $Source[$column.Name]
        $columnContext = "$Context column $($column.Name)"
        if ($null -eq $value) {
            if ($column.Required) { throw "$columnContext is required." }
            if ($column.Type -eq 'bool') { $record[$column.Name] = $false }
            continue
        }
        $record[$column.Name] = switch ($column.Type) {
            'text' { [string]$value }
            'int' { [int]$value }
            'money' { ConvertTo-ErDecimal $value $columnContext }
            'decimal' { ConvertTo-ErDecimal $value $columnContext }
            'bool' { [bool]$value }
            'choice' { Resolve-ErChoice $column $value $columnContext }
            'multichoice' {
                $values = @($value | ForEach-Object { Resolve-ErChoice $column $_ $columnContext } | Sort-Object -Unique)
                if ($values.Count -eq 0) { $null } else { $values -join ',' }
            }
            'date' { ConvertTo-ErDate $value $columnContext }
            'datetime' { ConvertTo-ErDateTime $value $columnContext }
            'lookup' {
                if (-not $CoreKeys[$column.Target].Contains($value)) { throw "$columnContext references unknown $($column.Target) '$value'." }
                New-EquipmentRentalId $column.Target $value
            }
            'customer' {
                $parts = ([string]$value).Split(':', 2)
                if ($parts.Count -ne 2 -or $parts[0] -notin $column.Targets) { throw "$columnContext must look like 'account:<key>' or 'contact:<key>'; found '$value'." }
                if (-not $CoreKeys[$parts[0]].Contains($parts[1])) { throw "$columnContext references unknown $($parts[0]) '$($parts[1])'." }
                , @($parts[0], (New-EquipmentRentalId $parts[0] $parts[1]))
            }
            default { throw "Unsupported column type '$($column.Type)'." }
        }
    }
    $record
}

#endregion

#region Generation

function New-EquipmentRentalDataset {
    <#
    .SYNOPSIS
        Generates one Equipment Rental dataset as NDJSON files plus manifest.json, without any Dataverse connectivity.
    .OUTPUTS
        The manifest as an ordered dictionary.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][ValidateSet('minimal', 'demo', 'standard', 'large')][string] $Dataset,
        [Parameter(Mandatory)][string] $OutputDirectory,
        [string] $DataDirectory = $script:DefaultDataDirectory
    )

    $config = Get-EquipmentRentalConfiguration -DataDirectory $DataDirectory
    $totals = $config.Datasets[$Dataset]
    if ($null -eq $totals) { throw "datasets.json does not define '$Dataset'." }
    $core = Import-ErCore $config
    $seed = $config.Seed
    $asOf = $config.AsOf
    $inv = $script:Invariant
    $words = $script:Words
    $domain = $script:ExampleDomain
    $away = [MidpointRounding]::AwayFromZero

    $generated = @{}
    foreach ($name in 'xrmt_equipmentcategory', 'xrmt_location', 'xrmt_tag', 'account', 'contact', 'xrmt_equipment', 'xrmt_rental') {
        $total = [int]$totals[$name]
        $coreCount = $core[$name].Count
        if ($total -lt $coreCount) { throw "Dataset '$Dataset' defines $total $name rows but core data alone has $coreCount." }
        $generated[$name] = $total - $coreCount
    }
    if ($generated['xrmt_tag'] -gt $words.TagNames.Count) { throw "Dataset '$Dataset' needs more generated tags than the word list provides." }
    if ($generated['contact'] -lt $generated['account']) { throw "Dataset '$Dataset' must generate at least one contact per generated account." }

    $OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
    $writers = [ordered]@{}
    foreach ($table in $script:Tables.Values) {
        $writers[$table.Name] = [ErTableWriter]::new((Join-Path $OutputDirectory $table.File), $table.Columns)
    }
    $stats = [ErStatistics]::new()
    $referenceCreated = [datetime]::new(2023, 1, 2, 9, 0, 0, [DateTimeKind]::Utc)
    $status = $script:Statuses

    try {
        #region Categories
        $categoryPool = [Collections.Generic.List[object]]::new()
        $roots = [Collections.Generic.List[guid]]::new()
        $levels = @{}
        foreach ($item in $core['xrmt_equipmentcategory']) {
            $record = $item.Record
            $parent = $record['xrmt_parentcategoryid']
            $level = if ($null -eq $parent) { 1 } else { $levels[$parent] + 1 }
            if ($null -ne $parent -and -not $levels.ContainsKey($parent)) { throw "Core category '$($item.Key)' must follow its parent." }
            $levels[$record['xrmt_equipmentcategoryid']] = $level
            if ($level -eq 1) { $roots.Add($record['xrmt_equipmentcategoryid']) }
            $record['overriddencreatedon'] = $referenceCreated
            $writers['xrmt_equipmentcategory'].Write($record)
            $categoryPool.Add([pscustomobject]@{ Id = $record['xrmt_equipmentcategoryid']; Rate = $record['xrmt_defaultdailyrate'] })
        }
        for ($i = 1; $i -le $generated['xrmt_equipmentcategory']; $i++) {
            $rng = [ErRandom]::new($seed, "xrmt_equipmentcategory:$i")
            $key = 'CAT-G' + $i.ToString('D3', $inv)
            # Generated categories hang below core roots only, so core leaf categories stay childless in every dataset.
            $parent = if ($rng.Percent(80)) { $roots[$rng.Next($roots.Count)] } else { $null }
            $rate = if ($rng.Percent(90)) { [decimal]$rng.Between(40, 2000) / 2 } else { $null }
            $id = New-EquipmentRentalId xrmt_equipmentcategory $key
            $writers['xrmt_equipmentcategory'].Write(@{
                    xrmt_equipmentcategoryid = $id
                    xrmt_name                = $words.CategoryNames[($i - 1) % $words.CategoryNames.Count]
                    xrmt_code                = $key
                    xrmt_parentcategoryid    = $parent
                    xrmt_defaultdailyrate    = $rate
                    xrmt_description         = if ($rng.Percent(30)) { 'Generated category for documentation and testing.' } else { $null }
                    statecode                = 0
                    statuscode               = 1
                    overriddencreatedon      = $referenceCreated.AddDays($i)
                })
            $categoryPool.Add([pscustomobject]@{ Id = $id; Rate = $rate })
        }
        #endregion

        #region Locations
        $locationPool = [Collections.Generic.List[guid]]::new()
        $locationTypes = @($script:Choices.locationtype.Values)
        foreach ($item in $core['xrmt_location']) {
            $item.Record['overriddencreatedon'] = $referenceCreated
            $writers['xrmt_location'].Write($item.Record)
            if (-not $item.Isolated) { $locationPool.Add($item.Record['xrmt_locationid']) }
        }
        for ($i = 1; $i -le $generated['xrmt_location']; $i++) {
            $rng = [ErRandom]::new($seed, "xrmt_location:$i")
            $key = 'LOC-G' + $i.ToString('D3', $inv)
            $city = $words.Cities[($i - 1) % $words.Cities.Count]
            $round = [int][Math]::Floor(($i - 1) / $words.Cities.Count)
            $type = $rng.Weighted($locationTypes, @(60, 30, 10))
            $label = @($script:Choices.locationtype.Keys)[$locationTypes.IndexOf($type)]
            $id = New-EquipmentRentalId xrmt_location $key
            $code = $key.ToLowerInvariant()
            $writers['xrmt_location'].Write(@{
                    xrmt_locationid     = $id
                    xrmt_name           = "$($city[0]) $label" + $(if ($round -gt 0) { " $($round + 1)" } else { '' })
                    xrmt_code           = $key
                    xrmt_locationtype   = $type
                    xrmt_timezonecode   = $city[1]
                    xrmt_latitude       = [decimal]::Parse($city[2], $inv)
                    xrmt_longitude      = [decimal]::Parse($city[3], $inv)
                    xrmt_capacity       = $rng.Next(501)
                    xrmt_email          = "$code@$domain"
                    xrmt_website        = "https://$domain/locations/$code"
                    statecode           = 0
                    statuscode          = 1
                    overriddencreatedon = $referenceCreated.AddDays($i)
                })
            $locationPool.Add($id)
        }
        #endregion

        #region Tags
        $tagPool = [Collections.Generic.List[guid]]::new()
        $tagIds = @{}
        foreach ($item in $core['xrmt_tag']) {
            $item.Record['overriddencreatedon'] = $referenceCreated
            $writers['xrmt_tag'].Write($item.Record)
            $tagPool.Add($item.Record['xrmt_tagid'])
            $tagIds[$item.Key] = $item.Record['xrmt_tagid']
        }
        for ($i = 1; $i -le $generated['xrmt_tag']; $i++) {
            $rng = [ErRandom]::new($seed, "xrmt_tag:$i")
            $name = $words.TagNames[$i - 1]
            $id = New-EquipmentRentalId xrmt_tag $name
            $writers['xrmt_tag'].Write(@{
                    xrmt_tagid          = $id
                    xrmt_name           = $name
                    xrmt_color          = if ($rng.Percent(80)) { $words.Colors[$rng.Next($words.Colors.Count)] } else { $null }
                    statecode           = 0
                    statuscode          = 1
                    overriddencreatedon = $referenceCreated.AddDays($i)
                })
            $tagPool.Add($id)
        }
        #endregion

        #region Accounts and contacts
        $accountPool = [Collections.Generic.List[object]]::new()
        $tiers = @($script:Choices.customertier.Values)
        foreach ($item in $core['account']) {
            $item.Record['overriddencreatedon'] = $referenceCreated
            $writers['account'].Write($item.Record)
            if ($null -ne $item.Record['primarycontactid']) { $stats.Increment('account.withPrimaryContact') }
            if (-not $item.Isolated) { $accountPool.Add([pscustomobject]@{ Id = $item.Record['accountid']; PrimaryContact = $item.Record['primarycontactid'] }) }
        }
        for ($i = 1; $i -le $generated['account']; $i++) {
            $rng = [ErRandom]::new($seed, "account:$i")
            $key = 'ER-A' + $i.ToString('D5', $inv)
            $id = New-EquipmentRentalId account $key
            $primary = New-EquipmentRentalId contact ('c' + $i.ToString('D5', $inv) + "@$domain")
            $writers['account'].Write(@{
                    accountid           = $id
                    name                = $words.CompanyPrefixes[$rng.Next($words.CompanyPrefixes.Count)] + ' ' + $words.CompanySuffixes[$rng.Next($words.CompanySuffixes.Count)]
                    accountnumber       = $key
                    xrmt_customertier   = if ($rng.Percent(85)) { $tiers[$rng.Next(3)] } else { $null }
                    xrmt_region         = $words.Regions[$rng.Next($words.Regions.Count)]
                    telephone1          = '+1 555 0' + $rng.Between(100, 199).ToString($inv)
                    emailaddress1       = 'info.' + $key.ToLowerInvariant() + "@$domain"
                    primarycontactid    = $primary
                    statecode           = 0
                    statuscode          = 1
                    overriddencreatedon = $asOf.AddDays(-$rng.Between(30, 1500)).Date.AddHours(9)
                })
            $stats.Increment('account.withPrimaryContact')
            $accountPool.Add([pscustomobject]@{ Id = $id; PrimaryContact = $primary })
        }

        $contactPool = [Collections.Generic.List[guid]]::new()
        foreach ($item in $core['contact']) {
            $item.Record['overriddencreatedon'] = $referenceCreated
            $writers['contact'].Write($item.Record)
            $parent = $item.Record['parentcustomerid']
            if ($null -ne $parent) { $stats.Increment("contact.parent.$($parent[0])") }
            if (-not $item.Isolated) { $contactPool.Add($item.Record['contactid']) }
        }
        $firstAccount = $accountPool.Count - $generated['account']
        for ($i = 1; $i -le $generated['contact']; $i++) {
            $rng = [ErRandom]::new($seed, "contact:$i")
            $key = 'c' + $i.ToString('D5', $inv) + "@$domain"
            $id = New-EquipmentRentalId contact $key
            # Contact i is the primary contact of generated account i, which closes the account <-> contact cycle.
            $parent = if ($i -le $generated['account']) {
                , @('account', $accountPool[$firstAccount + $i - 1].Id)
            }
            elseif ($rng.Percent(50)) {
                , @('account', $accountPool[$rng.Next($accountPool.Count)].Id)
            }
            else { $null }
            $writers['contact'].Write(@{
                    contactid           = $id
                    firstname           = $words.FirstNames[$rng.Next($words.FirstNames.Count)]
                    lastname            = $words.LastNames[$rng.Next($words.LastNames.Count)]
                    emailaddress1       = $key
                    jobtitle            = if ($rng.Percent(50)) { $words.JobTitles[$rng.Next($words.JobTitles.Count)] } else { $null }
                    telephone1          = if ($rng.Percent(40)) { '+1 555 0' + $rng.Between(100, 199).ToString($inv) } else { $null }
                    parentcustomerid    = $parent
                    statecode           = 0
                    statuscode          = 1
                    overriddencreatedon = $asOf.AddDays(-$rng.Between(30, 1500)).Date.AddHours(9)
                })
            if ($null -ne $parent) { $stats.Increment('contact.parent.account') }
            $contactPool.Add($id)
        }
        #endregion

        #region Equipment and tags
        $equipmentPool = [Collections.Generic.List[object]]::new()
        $equipmentIds = @{}
        $conditions = @($script:Choices.conditiongrade.Values)
        $requirementValues = @($script:Choices.requirements.Values)
        $equipmentStatuses = $status['xrmt_equipment']
        foreach ($item in $core['xrmt_equipment']) {
            $record = $item.Record
            $record['overriddencreatedon'] = if ($null -ne $record['xrmt_purchasedate']) { $record['xrmt_purchasedate'].AddHours(9) } else { $referenceCreated }
            $writers['xrmt_equipment'].Write($record)
            $stats.Increment("xrmt_equipment.status.$($item.Status)")
            $equipmentIds[$item.Key] = [pscustomobject]@{ Id = $record['xrmt_equipmentid']; Rate = $record['xrmt_dailyrate'] }
            foreach ($tag in @($item.Source['tags'])) {
                if ($null -eq $tag) { continue }
                if (-not $tagIds.ContainsKey($tag)) { throw "Core equipment '$($item.Key)' references unknown tag '$tag'." }
                $writers['xrmt_equipment_tag'].Write(@{ xrmt_equipmentid = $record['xrmt_equipmentid']; xrmt_tagid = $tagIds[$tag] })
            }
            if (-not $item.Isolated -and $record['statecode'] -eq 0) {
                $equipmentPool.Add([pscustomobject]@{ Id = $record['xrmt_equipmentid']; Serialized = [bool]$record['xrmt_isserialized']; Rate = $record['xrmt_dailyrate'] })
            }
        }
        $purchaseStart = [datetime]::new(2018, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        $serviceStart = [datetime]::new(2026, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        for ($i = 1; $i -le $generated['xrmt_equipment']; $i++) {
            $rng = [ErRandom]::new($seed, "xrmt_equipment:$i")
            $key = 'EQ-G' + $i.ToString('D5', $inv)
            $id = [ErId]::Create($script:NamespaceBytes, 'xrmt_equipment:' + $key)
            $label = $rng.Weighted(@('Available', 'In maintenance', 'Retired'), @(90, 5, 5))
            $state = $equipmentStatuses[$label]
            $serialized = $rng.Percent(70)
            $category = $categoryPool[$rng.Next($categoryPool.Count)]
            $requirements = [Collections.Generic.List[int]]::new()
            foreach ($value in $requirementValues) { if ($rng.Percent(25)) { $requirements.Add($value) } }
            $purchase = $purchaseStart.AddDays($rng.Next(2922))
            $baseRate = if ($null -ne $category.Rate) { [decimal]$category.Rate } else { [decimal]50 }
            $rate = [decimal]::Round($baseRate * $rng.Between(80, 120) / 50, 0, $away) / 2
            if ($rate -lt 0.5) { $rate = [decimal]0.5 }
            $writers['xrmt_equipment'].Write(@{
                    xrmt_equipmentid    = $id
                    xrmt_name           = $words.EquipmentNouns[$rng.Next($words.EquipmentNouns.Count)] + ' ' + $words.ModelLetters[$rng.Next($words.ModelLetters.Count)] + '-' + $rng.Between(10, 990).ToString($inv)
                    xrmt_assettag       = $key
                    xrmt_serialnumber   = if ($serialized) { 'SN-G' + $i.ToString('D5', $inv) } else { $null }
                    xrmt_categoryid     = $category.Id
                    xrmt_homelocationid = if ($rng.Percent(90)) { $locationPool[$rng.Next($locationPool.Count)] } else { $null }
                    xrmt_condition      = $rng.Weighted($conditions, @(10, 30, 40, 15, 5))
                    xrmt_requirements   = if ($requirements.Count -gt 0) { $requirements -join ',' } else { $null }
                    xrmt_purchasedate   = $purchase
                    xrmt_nextserviceon  = $serviceStart.AddDays($rng.Next(365))
                    xrmt_purchaseprice  = [decimal]$rng.Between(500, 250000)
                    xrmt_dailyrate      = $rate
                    xrmt_weightkg       = [decimal]$rng.Between(50, 250000) / 10
                    xrmt_meterhours     = $rng.Next(20001)
                    xrmt_isserialized   = $serialized
                    statecode           = $state[0]
                    statuscode          = $state[1]
                    overriddencreatedon = $purchase.AddHours(9)
                })
            $stats.Increment("xrmt_equipment.status.$label")
            $tagCount = $rng.Next(4)
            $chosen = [Collections.Generic.HashSet[int]]::new()
            while ($chosen.Count -lt $tagCount) {
                $index = $rng.Next($tagPool.Count)
                if ($chosen.Add($index)) { $writers['xrmt_equipment_tag'].Write(@{ xrmt_equipmentid = $id; xrmt_tagid = $tagPool[$index] }) }
            }
            if ($state[0] -eq 0) { $equipmentPool.Add([pscustomobject]@{ Id = $id; Serialized = $serialized; Rate = $rate }) }
        }
        #endregion

        #region Rentals and lines
        $rentalWriter = $writers['xrmt_rental']
        $lineWriter = $writers['xrmt_rentalline']
        $rentalStatuses = $status['xrmt_rental']
        $lineState = $status['Default']['Active']
        $bookingLimit = $asOf.AddHours(-15)

        # Writes one rental and its lines and accumulates manifest statistics. Shared by core and generated rentals.
        $emit = {
            param([hashtable] $rental, [string] $label, [object[]] $lines)
            $days = ($rental['xrmt_dueon'].Date - $rental['xrmt_pickupon'].Date).Days
            $total = [decimal]0
            $quantity = 0
            $number = 0
            foreach ($line in $lines) {
                $number++
                $lineKey = $rental['xrmt_rentalnumber'] + '/' + $number.ToString($inv)
                $line['xrmt_rentallineid'] = [ErId]::Create($script:NamespaceBytes, 'xrmt_rentalline:' + $lineKey)
                $line['xrmt_name'] = $lineKey
                $line['xrmt_rentalid'] = $rental['xrmt_rentalid']
                $line['xrmt_linenumber'] = $number
                $line['statecode'] = $lineState[0]
                $line['statuscode'] = $lineState[1]
                $line['overriddencreatedon'] = $rental['overriddencreatedon']
                $lineTotal = [decimal]$line['xrmt_quantity'] * [decimal]$line['xrmt_dailyrate'] * $days
                $total += $lineTotal
                $quantity += $line['xrmt_quantity']
                $lineWriter.Write($line)
            }
            $rental['xrmt_totalamount'] = $total
            $stats.Add('xrmt_rentalline.quantity', $quantity)
            $stats.Add('xrmt_rentalline.days', $days * $number)
            $stats.Add('xrmt_rentalline.lineTotal', $total)
            $rentalWriter.Write($rental)
            $stats.Increment("xrmt_rental.status.$label")
            $stats.Increment("xrmt_rental.customer.$($rental['xrmt_customerid'][0])")
            if ($lines.Count -eq 0) { $stats.Increment('xrmt_rental.withoutLines') }
            $stats.Add('xrmt_rental.totalAmount', $total)
            $stats.Range('xrmt_rental.pickupOn', $rental['xrmt_pickupon'])
        }

        foreach ($item in $core['xrmt_rental']) {
            $record = $item.Record
            $created = $record['xrmt_pickupon'].AddDays(-7).Date.AddHours(9)
            if ($created -gt $bookingLimit) { $created = $bookingLimit }
            $record['overriddencreatedon'] = $created
            $lines = [Collections.Generic.List[object]]::new()
            foreach ($source in @($item.Source['lines'])) {
                if ($null -eq $source) { continue }
                $context = "Core rental '$($item.Key)' line $($lines.Count + 1)"
                $line = ConvertFrom-ErCoreRecord $script:Tables['xrmt_rentalline'] $source $core['KeySets'] @() $context
                $lines.Add($line)
            }
            & $emit $record $item.Status $lines.ToArray()
        }

        $pickupStart = [datetime]::new(2024, 1, 1, 0, 0, 0, [DateTimeKind]::Utc)
        $channels = @($script:Choices.channel.Values)
        $discounts = @(0, 5, 10)
        for ($i = 1; $i -le $generated['xrmt_rental']; $i++) {
            $rng = [ErRandom]::new($seed, "xrmt_rental:$i")
            # Draws that do not depend on pool sizes come first, so line counts, dates and statuses of rental i are
            # identical in every dataset that contains it; only references to pooled records differ.
            $lineCount = $rng.Between(1, 4)
            # Pickup and due share a time of day between 10:00 and 11:59 UTC. That keeps the calendar-day difference
            # identical in every UTC offset from -12 to +14, so DIFFINDAYS-based calculated columns match the generator.
            $pickup = $pickupStart.AddDays($rng.Next(822)).AddMinutes(600 + $rng.Next(120))
            $due = $pickup.AddDays($rng.Between(1, 28))
            $label = if ($due -le $asOf) {
                if ($rng.Percent(4)) { 'Cancelled' } else { 'Returned' }
            }
            elseif ($pickup -le $asOf) { 'On rent' }
            elseif ($rng.Percent(80)) { 'Reserved' }
            else { 'Draft' }
            $returned = $null
            if ($label -eq 'Returned') {
                $returned = $due.AddMinutes($rng.Between(-1440, 2880))
                if ($returned -le $pickup) { $returned = $pickup.AddHours(1) }
                if ($returned -gt $asOf) { $returned = $asOf.AddHours(-1) }
            }
            $created = $pickup.AddDays(-$rng.Between(1, 30)).Date.AddHours(9)
            if ($created -gt $bookingLimit) { $created = $bookingLimit }
            $state = $rentalStatuses[$label]

            if ($rng.Percent(60)) {
                $account = $accountPool[$rng.Next($accountPool.Count)]
                $customer = @('account', $account.Id)
                $siteContact = if ($null -ne $account.PrimaryContact -and $rng.Percent(70)) { $account.PrimaryContact } else { $null }
            }
            else {
                $customer = @('contact', $contactPool[$rng.Next($contactPool.Count)])
                $siteContact = $null
            }
            $pickupLocation = $locationPool[$rng.Next($locationPool.Count)]
            $returnRoll = $rng.Next(100)
            $returnLocation = if ($returnRoll -lt 70) { $pickupLocation } elseif ($returnRoll -lt 90) { $locationPool[$rng.Next($locationPool.Count)] } else { $null }
            $key = 'R-' + $i.ToString('D6', $inv)
            $rental = @{
                xrmt_rentalid         = [ErId]::Create($script:NamespaceBytes, 'xrmt_rental:' + $key)
                xrmt_rentalnumber     = $key
                xrmt_customerid       = $customer
                xrmt_sitecontactid    = $siteContact
                xrmt_pickuplocationid = $pickupLocation
                xrmt_returnlocationid = $returnLocation
                xrmt_pickupon         = $pickup
                xrmt_dueon            = $due
                xrmt_returnedon       = $returned
                xrmt_channel          = if ($rng.Percent(95)) { $channels[$rng.Next($channels.Count)] } else { $null }
                xrmt_depositpaid      = $rng.Percent(70)
                xrmt_notes            = if ($rng.Percent(10)) { $words.Notes[$rng.Next($words.Notes.Count)] } else { $null }
                statecode             = $state[0]
                statuscode            = $state[1]
                overriddencreatedon   = $created
            }

            $lines = [object[]]::new($lineCount)
            $used = [Collections.Generic.HashSet[guid]]::new()
            for ($n = 0; $n -lt $lineCount; $n++) {
                do { $equipment = $equipmentPool[$rng.Next($equipmentPool.Count)] } while (-not $used.Add($equipment.Id))
                $lines[$n] = @{
                    xrmt_equipmentid     = $equipment.Id
                    xrmt_quantity        = if ($equipment.Serialized) { 1 } else { $rng.Between(1, 5) }
                    xrmt_dailyrate       = [decimal]::Round($equipment.Rate * (100 - $discounts[$rng.Next(3)]) / 100, 2, $away)
                    xrmt_returncondition = if ($label -eq 'Returned') { $rng.Weighted($conditions, @(5, 25, 50, 15, 5)) } else { $null }
                }
            }
            & $emit $rental $label $lines
        }
        #endregion
    }
    finally {
        foreach ($writer in $writers.Values) { $writer.Close() }
    }

    $manifest = New-ErManifest $Dataset $config $writers $stats
    $json = ConvertTo-ErManifestJson $manifest
    [IO.File]::WriteAllText((Join-Path $OutputDirectory 'manifest.json'), $json, [Text.UTF8Encoding]::new($false))
    $manifest
}

function script:New-ErManifest {
    param([string] $Dataset, [pscustomobject] $Configuration, [Collections.Specialized.OrderedDictionary] $Writers, [ErStatistics] $Stats)

    $inv = $script:Invariant
    $tables = [ordered]@{}
    $rows = 0L
    foreach ($name in $Writers.Keys) {
        $writer = $Writers[$name]
        $stream = [IO.File]::OpenRead($writer.Path)
        try { $hash = [Convert]::ToHexStringLower([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        $tables[$name] = [ordered]@{ rows = $writer.Count; bytes = (Get-Item -LiteralPath $writer.Path).Length; sha256 = $hash }
        $rows += $writer.Count
    }
    $counter = { param($name) [long]$Stats.Counters[$name] }
    $money = { param($name) ([decimal]$Stats.Sums[$name]).ToString('0.00', $inv) }
    $whole = { param($name) ([decimal]$Stats.Sums[$name]).ToString('0', $inv) }
    $byStatus = { param($table) $result = [ordered]@{}; foreach ($label in $script:Statuses[$table].Keys) { $result[$label] = & $counter "$table.status.$label" }; $result }
    $format = "yyyy-MM-dd'T'HH:mm:ss'Z'"

    [ordered]@{
        dataset          = $Dataset
        generatorVersion = $Configuration.GeneratorVersion
        seed             = $Configuration.Seed
        asOf             = $Configuration.AsOf.ToString($format, $inv)
        rows             = $rows
        tables           = $tables
        aggregates       = [ordered]@{
            account         = [ordered]@{ withPrimaryContact = & $counter 'account.withPrimaryContact' }
            contact         = [ordered]@{ withParentAccount = & $counter 'contact.parent.account'; withParentContact = & $counter 'contact.parent.contact' }
            xrmt_equipment  = [ordered]@{ byStatus = & $byStatus 'xrmt_equipment' }
            xrmt_rental     = [ordered]@{
                byStatus         = & $byStatus 'xrmt_rental'
                accountCustomers = & $counter 'xrmt_rental.customer.account'
                contactCustomers = & $counter 'xrmt_rental.customer.contact'
                withoutLines     = & $counter 'xrmt_rental.withoutLines'
                totalAmount      = & $money 'xrmt_rental.totalAmount'
                firstPickupOn    = $Stats.Minimums['xrmt_rental.pickupOn'].ToString($format, $inv)
                lastPickupOn     = $Stats.Maximums['xrmt_rental.pickupOn'].ToString($format, $inv)
            }
            xrmt_rentalline = [ordered]@{
                quantity  = & $whole 'xrmt_rentalline.quantity'
                days      = & $whole 'xrmt_rentalline.days'
                lineTotal = & $money 'xrmt_rentalline.lineTotal'
            }
        }
    }
}

function script:ConvertTo-ErManifestJson([Collections.IDictionary] $Manifest) {
    (($Manifest | ConvertTo-Json -Depth 8) -replace "`r`n", "`n") + "`n"
}

#endregion

#region Transitions and ownership

function script:Read-ErIdSet([string] $Directory, [pscustomobject] $Table, [switch] $List) {
    $path = Join-Path $Directory $Table.File
    # Assign in each branch: emitting an empty collection from an if-statement would enumerate it to $null.
    if ($List) { $collection = [Collections.Generic.List[string]]::new() }
    else { $collection = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal) }
    if (-not [string]::IsNullOrEmpty($Directory) -and (Test-Path -LiteralPath $path)) {
        foreach ($line in [IO.File]::ReadLines($path)) {
            if ($null -eq $Table.Id) {
                [void]$collection.Add($line)
            }
            else {
                # Every row starts with {"<primary id>":"<guid>", so the ID can be read without parsing the row.
                [void]$collection.Add($line.Substring($Table.Id.Length + 5, 36))
            }
        }
    }
    , $collection
}

function Get-EquipmentRentalTransition {
    <#
    .SYNOPSIS
        Plans a dataset transition from the fixture rows currently present (-From) to a target dataset (-To).
    .DESCRIPTION
        Both arguments are generated dataset directories; -From may be omitted for an empty environment. The plan
        upserts every target row in dependency order, then removes rows that are not part of the target, children
        first. Retained rows are always upserted before anything is removed, so no retained row ever references a
        removed one. Memory is proportional to the target dataset only.
    #>
    [CmdletBinding()]
    param(
        [string] $From,
        [Parameter(Mandatory)][string] $To,
        [switch] $IncludeIds
    )

    $plan = [ordered]@{}
    foreach ($table in $script:Tables.Values) {
        $target = Read-ErIdSet $To $table
        $retained = 0
        $removed = [Collections.Generic.List[string]]::new()
        if ($From) {
            foreach ($id in (Read-ErIdSet $From $table -List)) {
                if ($target.Contains($id)) { $retained++ } else { $removed.Add($id) }
            }
        }
        $plan[$table.Name] = [pscustomobject]@{
            Table    = $table.Name
            Target   = $target.Count
            Retained = $retained
            Added    = $target.Count - $retained
            Removed  = $removed.Count
            RemovedIds = if ($IncludeIds) { $removed } else { $null }
            AddedIds   = $null
        }
        if ($IncludeIds) {
            $existing = Read-ErIdSet $From $table
            $added = [Collections.Generic.List[string]]::new()
            foreach ($id in $target) { if (-not $existing.Contains($id)) { $added.Add($id) } }
            $plan[$table.Name].AddedIds = $added
        }
    }

    # Categories must be removed leaf first; the hierarchy of the rows being removed is read from -From.
    $categoryOrder = @()
    if ($From -and $plan['xrmt_equipmentcategory'].Removed -gt 0) {
        $parents = @{}
        foreach ($line in [IO.File]::ReadLines((Join-Path $From 'xrmt_equipmentcategory.ndjson'))) {
            $row = $line | ConvertFrom-Json
            $parents[$row.xrmt_equipmentcategoryid] = $row._xrmt_parentcategoryid_value
        }
        $targetCategories = Read-ErIdSet $To $script:Tables['xrmt_equipmentcategory']
        $removedCategories = (Read-ErIdSet $From $script:Tables['xrmt_equipmentcategory'] -List) | Where-Object { -not $targetCategories.Contains($_) }
        $categoryOrder = @($removedCategories | Sort-Object -Property @{ Expression = {
                    $depth = 0; $current = $_
                    while ($null -ne $parents[$current]) { $depth++; $current = $parents[$current] }
                    -$depth
                }
            }, @{ Expression = { $_ } })
    }

    $steps = [Collections.Generic.List[object]]::new()
    $add = { param($phase, $table, $operation, $count, $note) if ($count -gt 0 -or $phase -in 'Guard', 'Verify', 'Stamp') { $steps.Add([pscustomobject]@{ Order = $steps.Count + 1; Phase = $phase; Table = $table; Operation = $operation; Rows = $count; Note = $note }) } }
    & $add 'Guard' $null 'Verify target identity, then classify every existing row by ownership' 0 'Stop on any Conflict'
    & $add 'Guard' $null 'Mark the fixture stamp incomplete' 0 'Read-only tests fail closed from here on'
    & $add 'Upsert' 'xrmt_equipmentcategory' 'Upsert, parents before children' $plan['xrmt_equipmentcategory'].Target $null
    & $add 'Upsert' 'xrmt_location' 'Upsert' $plan['xrmt_location'].Target $null
    & $add 'Upsert' 'xrmt_tag' 'Upsert' $plan['xrmt_tag'].Target $null
    & $add 'Upsert' 'account' 'Upsert without primarycontactid' $plan['account'].Target $null
    & $add 'Upsert' 'contact' 'Upsert' $plan['contact'].Target $null
    & $add 'Upsert' 'xrmt_equipment' 'Upsert' $plan['xrmt_equipment'].Target $null
    & $add 'Upsert' 'account' 'Update primarycontactid' $plan['account'].Target 'Closes the account <-> contact cycle'
    & $add 'Upsert' 'xrmt_equipment_tag' 'Associate missing pairs' $plan['xrmt_equipment_tag'].Added 'N:N association is not idempotent'
    & $add 'Upsert' 'xrmt_rental' 'Upsert' $plan['xrmt_rental'].Target $null
    & $add 'Upsert' 'xrmt_rentalline' 'Upsert' $plan['xrmt_rentalline'].Target $null
    & $add 'Remove' 'xrmt_equipment_tag' 'Disassociate pairs not in target' $plan['xrmt_equipment_tag'].Removed $null
    foreach ($name in 'xrmt_rentalline', 'xrmt_rental', 'xrmt_equipment', 'contact', 'account', 'xrmt_tag', 'xrmt_location') {
        & $add 'Remove' $name 'Delete rows not in target' $plan[$name].Removed 'Fixture-owned rows only; 404 counts as deleted'
    }
    & $add 'Remove' 'xrmt_equipmentcategory' 'Delete rows not in target, leaves first' $plan['xrmt_equipmentcategory'].Removed $null
    & $add 'Verify' $null 'Compare fixture rows with the target manifest' 0 $null
    & $add 'Stamp' $null 'Write the fixture stamp for the target dataset' 0 'Only after verification passes'

    [pscustomobject]@{
        Tables        = $plan
        Steps         = $steps
        CategoryOrder = $categoryOrder
    }
}

function Test-EquipmentRentalKey {
    <#
    .SYNOPSIS
        Returns $true when a natural key belongs to the Equipment Rental fixture universe (core or generated),
        compared case-insensitively like Dataverse alternate keys.
    #>
    [CmdletBinding()]
    [OutputType([bool])]
    param(
        [Parameter(Mandatory)][ValidateSet('xrmt_equipmentcategory', 'xrmt_location', 'xrmt_tag', 'account', 'contact', 'xrmt_equipment', 'xrmt_rental', 'xrmt_rentalline')][string] $Table,
        [Parameter(Mandatory)][AllowEmptyString()][string] $Key,
        [string] $DataDirectory = $script:DefaultDataDirectory
    )

    if (-not $script:CoreKeyCache -or $script:CoreKeyCache.Directory -ne $DataDirectory) {
        $config = Get-EquipmentRentalConfiguration -DataDirectory $DataDirectory
        $script:CoreKeyCache = @{ Directory = $DataDirectory; Keys = (Import-ErCore $config)['KeySets'] }
    }
    $keys = $script:CoreKeyCache.Keys
    if ($Table -eq 'xrmt_rentalline') {
        $parts = $Key -split '/(?=\d+$)'
        return $parts.Count -eq 2 -and (Test-EquipmentRentalKey -Table xrmt_rental -Key $parts[0] -DataDirectory $DataDirectory)
    }
    if ($keys[$Table].Contains($Key)) { return $true }
    if ($Table -eq 'xrmt_tag') { return [bool]($script:Words.TagNames | Where-Object { $_ -ieq $Key }) }
    $Key -imatch $script:GeneratedKeyPatterns[$Table]
}

function Get-EquipmentRentalRowOwnership {
    <#
    .SYNOPSIS
        Classifies an existing Dataverse row as Fixture, Conflict or Foreign before it is overwritten or deleted.
    .DESCRIPTION
        Fixture   The row ID equals the UUIDv5 of its natural key. Only the generator can produce this, so the row is
                  owned by the fixture and may be upserted or deleted.
        Conflict  The row uses a fixture natural key (case-insensitively) but a different ID, or it was found at an
                  expected fixture ID but carries a different key. Provisioning must stop; nothing is overwritten.
        Foreign   Anything else. Never modified or deleted.
    #>
    [CmdletBinding()]
    [OutputType([string])]
    param(
        [Parameter(Mandatory)][ValidateSet('xrmt_equipmentcategory', 'xrmt_location', 'xrmt_tag', 'account', 'contact', 'xrmt_equipment', 'xrmt_rental', 'xrmt_rentalline')][string] $Table,
        [Parameter(Mandatory)][guid] $Id,
        [AllowNull()][AllowEmptyString()][string] $Key,
        [string] $ExpectedKey,
        [string] $DataDirectory = $script:DefaultDataDirectory
    )

    if ($PSBoundParameters.ContainsKey('ExpectedKey') -and $Key -cne $ExpectedKey) { return 'Conflict' }
    if ([string]::IsNullOrEmpty($Key)) { return 'Foreign' }
    if ((New-EquipmentRentalId $Table $Key) -eq $Id) { return 'Fixture' }
    if (Test-EquipmentRentalKey -Table $Table -Key $Key -DataDirectory $DataDirectory) { return 'Conflict' }
    'Foreign'
}

#endregion

Export-ModuleMember -Function New-EquipmentRentalDataset, New-EquipmentRentalId, Get-EquipmentRentalConfiguration,
Get-EquipmentRentalTransition, Get-EquipmentRentalRowOwnership, Test-EquipmentRentalKey

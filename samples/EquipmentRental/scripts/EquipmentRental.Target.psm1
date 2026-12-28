#Requires -Version 7.5
<#
    Target connection and verification shared by the Equipment Rental scripts that talk to Dataverse.

    Every script that touches an environment calls Connect-EquipmentRentalTarget first. It fails closed unless the
    environment answers with the expected organization ID and URL, and it never registers a default PSDataverse
    connection, so nothing can fall back to whatever environment a developer used last.

    Environment identity and credentials never live in source control. They come from parameters or from these
    variables (process scope first, then user scope):

        XRMTOOLS_TEST_URL                  Expected environment URL, for example https://contoso.crm.dynamics.com/
        XRMTOOLS_TEST_ORGANIZATION_ID      Expected organization ID
        XRMTOOLS_TEST_CLIENT_ID            Application (client) ID          } used only when no -Connection
        XRMTOOLS_TEST_TENANT_ID            Microsoft Entra tenant ID        } is supplied
        XRMTOOLS_TEST_CLIENT_SECRET        Application secret               }
#>

Set-StrictMode -Version 3.0

$script:PublisherUniqueName = 'XrmTools'
$script:PublisherPrefix = 'xrmt'
$script:PublisherOptionValuePrefix = 12881

function script:Get-ErSetting([string] $Name) {
    $value = [Environment]::GetEnvironmentVariable($Name, 'Process')
    if ([string]::IsNullOrWhiteSpace($value)) { $value = [Environment]::GetEnvironmentVariable($Name, 'User') }
    if ([string]::IsNullOrWhiteSpace($value)) { return $null }
    $value.Trim()
}

function script:ConvertTo-ErBaseUrl([string] $Url) {
    $uri = [Uri]::new($Url.Trim())
    if ($uri.Scheme -ne 'https') { throw "The environment URL must use https: '$Url'." }
    'https://' + $uri.Host.ToLowerInvariant() + '/'
}

function Connect-EquipmentRentalTarget {
    <#
    .SYNOPSIS
        Connects to the expected Dataverse environment and verifies its identity before anything else happens.
    .DESCRIPTION
        Verification fails closed:
          1. WhoAmI must report the expected organization ID.
          2. RetrieveCurrentOrganization must report the same organization ID and a web application endpoint on the
             expected host.
        The returned target object is passed to every other function. It carries the PSDataverse connection, which
        is registered under a unique name with -NoDefault.
    #>
    [CmdletBinding()]
    param(
        [string] $EnvironmentUrl,
        [guid] $OrganizationId,
        # An existing PSDataverse connection, for example an interactive one. Its identity is still verified.
        [object] $Connection
    )

    if (-not $EnvironmentUrl) { $EnvironmentUrl = Get-ErSetting 'XRMTOOLS_TEST_URL' }
    if (-not $EnvironmentUrl) { throw 'No target environment. Pass -EnvironmentUrl or set XRMTOOLS_TEST_URL.' }
    if (-not $PSBoundParameters.ContainsKey('OrganizationId')) {
        $configured = Get-ErSetting 'XRMTOOLS_TEST_ORGANIZATION_ID'
        if (-not $configured) { throw 'No expected organization. Pass -OrganizationId or set XRMTOOLS_TEST_ORGANIZATION_ID.' }
        $OrganizationId = [guid]$configured
    }
    if ($OrganizationId -eq [guid]::Empty) { throw 'The expected organization ID must not be empty.' }
    $url = ConvertTo-ErBaseUrl $EnvironmentUrl

    # A module selected with Import-EquipmentRentalPSDataverse stays in use; nothing is re-imported over it.
    if (-not (Get-Module PSDataverse -All)) { Import-Module PSDataverse -Global -ErrorAction Stop }
    if (-not $Connection) {
        $clientId = Get-ErSetting 'XRMTOOLS_TEST_CLIENT_ID'
        $tenantId = Get-ErSetting 'XRMTOOLS_TEST_TENANT_ID'
        $secret = Get-ErSetting 'XRMTOOLS_TEST_CLIENT_SECRET'
        if (-not ($clientId -and $tenantId -and $secret)) {
            throw 'No connection. Pass -Connection or set XRMTOOLS_TEST_CLIENT_ID, XRMTOOLS_TEST_TENANT_ID and XRMTOOLS_TEST_CLIENT_SECRET.'
        }
        $secure = ConvertTo-SecureString $secret -AsPlainText -Force
        $secret = $null
        $Connection = Connect-Dataverse $url -ClientId $clientId -TenantId $tenantId -ClientSecret $secure `
            -Name ('equipmentrental-' + [guid]::NewGuid().ToString('N')) -NoDefault
    }
    elseif ((ConvertTo-ErBaseUrl ([string]$Connection.ServiceUrl)) -ne $url) {
        throw "The supplied connection targets '$($Connection.ServiceUrl)', not '$url'."
    }

    $target = [pscustomobject]@{ Connection = $Connection; Url = $url; OrganizationId = $OrganizationId; UniqueName = $null; FriendlyName = $null; UserId = $null }
    $whoAmI = Invoke-ErWebApi $target 'WhoAmI'
    if ([guid]$whoAmI.OrganizationId -ne $OrganizationId) {
        throw "Target verification failed: '$url' belongs to organization $($whoAmI.OrganizationId), not $OrganizationId."
    }
    $detail = (Invoke-ErWebApi $target "RetrieveCurrentOrganization(AccessType=@p)?@p=Microsoft.Dynamics.CRM.EndpointAccessType'Default'").Detail
    $webApplication = $null
    for ($i = 0; $i -lt $detail.Endpoints.Keys.Count; $i++) {
        if ($detail.Endpoints.Keys[$i] -eq 'WebApplication') { $webApplication = $detail.Endpoints.Values[$i] }
    }
    if ([guid]$detail.OrganizationId -ne $OrganizationId -or -not $webApplication -or (ConvertTo-ErBaseUrl $webApplication) -ne $url) {
        throw "Target verification failed: RetrieveCurrentOrganization does not confirm organization $OrganizationId at '$url'."
    }
    $target.UniqueName = $detail.UniqueName
    $target.FriendlyName = $detail.FriendlyName
    $target.UserId = [guid]$whoAmI.UserId
    Write-Verbose "Verified target $url (organization $OrganizationId, '$($detail.FriendlyName)')."
    $target
}

function Invoke-ErWebApi {
    <#
    .SYNOPSIS
        Sends one Web API request through PSDataverse and returns the parsed JSON response (or $null).
    .DESCRIPTION
        Bodies are serialized here, once, so metadata payloads keep their full depth. -SolutionUniqueName adds the
        MSCRM.SolutionUniqueName header, which places created components in that unmanaged solution. Failures
        surface Dataverse's own message; request headers, tokens and bodies are never included.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory, Position = 0)][pscustomobject] $Target,
        [Parameter(Mandatory, Position = 1)][string] $Uri,
        [ValidateSet('GET', 'POST', 'PATCH', 'PUT', 'DELETE')][string] $Method = 'GET',
        [object] $Body,
        [string] $SolutionUniqueName,
        [Collections.IDictionary] $Headers,
        # Return the PSDataverse response (status, headers, raw content) instead of parsed JSON.
        [switch] $Raw
    )

    $requestHeaders = @{}
    if ($Headers) { foreach ($key in $Headers.Keys) { $requestHeaders[$key] = [string]$Headers[$key] } }
    if ($SolutionUniqueName) { $requestHeaders['MSCRM.SolutionUniqueName'] = $SolutionUniqueName }
    $parameters = @{ Connection = $Target.Connection; Uri = $Uri; Method = $Method; ErrorAction = 'Stop' }
    if ($requestHeaders.Count) { $parameters.Headers = $requestHeaders }
    if ($null -ne $Body) {
        $parameters.Body = if ($Body -is [string]) { $Body } else { ConvertTo-Json -InputObject $Body -Depth 64 -Compress }
    }
    try {
        $response = Invoke-DataverseRequest @parameters
    }
    catch {
        throw "Dataverse rejected $Method $(($Uri -split '\?')[0]): $($_.Exception.Message)"
    }
    if ($response.Error) { throw "Dataverse rejected $Method $(($Uri -split '\?')[0]): $($response.Error)" }
    if ($Raw) { return $response }
    if ([string]::IsNullOrWhiteSpace($response.Content)) { return $null }
    # Dates stay ISO 8601 strings, exactly as Dataverse returned them.
    $response.Content | ConvertFrom-Json -Depth 64 -DateKind String
}

function Get-ErEntityIdFromResponse([object] $Response) {
    foreach ($name in 'OData-EntityId', 'odata-entityid') {
        if ($Response.Headers -and $Response.Headers.ContainsKey($name)) {
            $value = @($Response.Headers[$name])[0]
            if ($value -match '\(([0-9a-fA-F-]{36})\)\s*$') { return [guid]$Matches[1] }
        }
    }
    $null
}

function Assert-EquipmentRentalPublisher {
    <#
    .SYNOPSIS
        Verifies that the target has the XrmTools publisher with prefix xrmt and option value prefix 12881.
    #>
    [CmdletBinding()]
    [OutputType([guid])]
    param([Parameter(Mandatory)][pscustomobject] $Target)

    $publishers = @((Invoke-ErWebApi $Target "publishers?`$select=publisherid,uniquename,customizationprefix,customizationoptionvalueprefix&`$filter=uniquename eq '$script:PublisherUniqueName'").value)
    if ($publishers.Count -ne 1) { throw "Publisher '$script:PublisherUniqueName' was not found in the target." }
    $publisher = $publishers[0]
    if ($publisher.customizationprefix -ne $script:PublisherPrefix -or [int]$publisher.customizationoptionvalueprefix -ne $script:PublisherOptionValuePrefix) {
        throw "Publisher '$script:PublisherUniqueName' has prefix '$($publisher.customizationprefix)' and option value prefix $($publisher.customizationoptionvalueprefix); expected '$script:PublisherPrefix' and $script:PublisherOptionValuePrefix."
    }
    [guid]$publisher.publisherid
}

function Get-EquipmentRentalSolution {
    <#
    .SYNOPSIS
        Returns the EquipmentRental solution record from the target, or $null when it does not exist.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][pscustomobject] $Target, [string] $UniqueName = 'EquipmentRental')

    $solutions = @((Invoke-ErWebApi $Target "solutions?`$select=solutionid,uniquename,friendlyname,version,ismanaged,_publisherid_value&`$filter=uniquename eq '$UniqueName'").value)
    if ($solutions.Count -eq 0) { return $null }
    $solutions[0]
}

function Wait-ErAsyncOperation {
    <#
    .SYNOPSIS
        Waits for a system job to finish and throws unless it succeeded.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][pscustomobject] $Target,
        [Parameter(Mandatory)][guid] $AsyncOperationId,
        [int] $TimeoutSeconds = 1800
    )

    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    do {
        Start-Sleep -Seconds 5
        $job = Invoke-ErWebApi $Target "asyncoperations($AsyncOperationId)?`$select=statecode,statuscode,message,friendlymessage"
        if ($job.statecode -eq 3) {
            if ($job.statuscode -ne 30) {
                $message = if ($job.friendlymessage) { $job.friendlymessage } else { $job.message }
                throw "System job $AsyncOperationId ended with status $($job.statuscode): $message"
            }
            return $job
        }
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "System job $AsyncOperationId did not finish within $TimeoutSeconds seconds."
}

function Get-EquipmentRentalPSDataverseCapability {
    <#
    .SYNOPSIS
        Reports which PSDataverse capabilities the provisioning scripts rely on, from command metadata only.
    .DESCRIPTION
        Capabilities are detected from the commands a module exports, never from its version number, so a staged
        build is judged by what it actually offers. A bulk command counts as streaming only when one of its parameters
        binds rows from the pipeline; the rc1 commands take a materialized -Rows array and do not qualify.
    #>
    [CmdletBinding()]
    param([string] $ModuleName = 'PSDataverse')

    $commands = @{}
    foreach ($command in @(Get-Command -Module $ModuleName -ErrorAction SilentlyContinue)) { $commands[$command.Name] = $command }
    function Test-Parameters([string] $Command, [string[]] $Names) {
        $candidate = $commands[$Command]
        if (-not $candidate) { return $false }
        foreach ($name in $Names) { if (-not $candidate.Parameters.ContainsKey($name)) { return $false } }
        $true
    }
    function Test-PipelineInput([string] $Command) {
        $candidate = $commands[$Command]
        if (-not $candidate) { return $false }
        foreach ($parameter in $candidate.Parameters.Values) {
            foreach ($attribute in $parameter.Attributes) {
                if ($attribute -is [Management.Automation.ParameterAttribute] -and $attribute.ValueFromPipeline) { return $true }
            }
        }
        $false
    }
    $bulk = 'TableSetName', 'TableLogicalName', 'ChunkSize', 'MaxDop', 'Connection'
    [ordered]@{
        'Connect.Named'           = Test-Parameters 'Connect-Dataverse' 'Name', 'NoDefault', 'ClientSecret'
        'Request.Pipeline'        = (Test-Parameters 'Invoke-DataverseRequest' 'BatchSize', 'MaxDop', 'Connection') -and (Test-PipelineInput 'Invoke-DataverseRequest')
        'Bulk.Support'            = Test-Parameters 'Test-DataverseBulkOperationSupport' 'Connection'
        'Bulk.CreateMultiple'     = (Test-Parameters 'Invoke-DataverseCreateMultiple' $bulk) -and (Test-PipelineInput 'Invoke-DataverseCreateMultiple')
        'Bulk.UpdateMultiple'     = (Test-Parameters 'Invoke-DataverseUpdateMultiple' $bulk) -and (Test-PipelineInput 'Invoke-DataverseUpdateMultiple')
        'Bulk.UpsertMultiple'     = (Test-Parameters 'Invoke-DataverseUpsertMultiple' $bulk) -and (Test-PipelineInput 'Invoke-DataverseUpsertMultiple')
    }
}

function Import-EquipmentRentalPSDataverse {
    <#
    .SYNOPSIS
        Loads the explicitly selected PSDataverse build and reports its version and capabilities.
    .DESCRIPTION
        The caller must choose: a module path (a PSDataverse.psd1 file or the folder containing it), or the installed
        module with -UseInstalled. There is no silent fallback. A binary module cannot be unloaded, so if another
        PSDataverse is already loaded in this process the function refuses and asks for a new process.
    #>
    [CmdletBinding()]
    param(
        [string] $ModulePath,
        [switch] $UseInstalled,
        # Capabilities that must be present, for example 'Bulk.UpsertMultiple'.
        [string[]] $Require = @('Connect.Named', 'Request.Pipeline')
    )

    if ([bool]$ModulePath -eq [bool]$UseInstalled) {
        throw 'Select PSDataverse explicitly: -PSDataverseModulePath <PSDataverse.psd1 or its folder>, or -UseInstalledPSDataverse.'
    }
    # -All and -Global: the selection must be visible to every module and script in the process.
    $loaded = @(Get-Module PSDataverse -All)
    if ($ModulePath) {
        $manifest = [IO.Path]::GetFullPath($ModulePath)
        if (Test-Path -LiteralPath $manifest -PathType Container) { $manifest = Join-Path $manifest 'PSDataverse.psd1' }
        if (-not (Test-Path -LiteralPath $manifest -PathType Leaf)) { throw "PSDataverse module manifest '$manifest' was not found." }
        $base = Split-Path -Parent $manifest
        if ($loaded -and ($loaded | Where-Object { [IO.Path]::GetFullPath($_.ModuleBase).TrimEnd('\', '/') -ne $base.TrimEnd('\', '/') })) {
            throw "PSDataverse is already loaded from '$($loaded[0].ModuleBase)' in this process; start a new PowerShell process to use '$base'."
        }
        if (-not $loaded) { Import-Module $manifest -Global -ErrorAction Stop }
    }
    elseif (-not $loaded) {
        Import-Module PSDataverse -Global -ErrorAction Stop
    }

    # -All also lists the nested root module of the manifest; both share one ModuleBase.
    $all = @(Get-Module PSDataverse -All)
    $bases = @($all | ForEach-Object { [IO.Path]::GetFullPath($_.ModuleBase).TrimEnd('\', '/') } | Sort-Object -Unique)
    if ($bases.Count -ne 1) { throw "Expected one loaded PSDataverse module; found $($bases.Count) locations: $($bases -join ', ')." }
    $module = @($all | Where-Object ModuleType -EQ 'Manifest')
    $module = if ($module) { $module[0] } else { $all[0] }
    if ($ModulePath -and [IO.Path]::GetFullPath($module.ModuleBase).TrimEnd('\', '/') -ne $base.TrimEnd('\', '/')) {
        throw "PSDataverse was loaded from '$($module.ModuleBase)', not from the selected '$base'."
    }
    $capabilities = Get-EquipmentRentalPSDataverseCapability
    $missing = @($Require | Where-Object { -not $capabilities[$_] })
    # Loaded entries can be the binary or script root modules, which carry assembly versions; the manifest is
    # authoritative for the module version and prerelease label.
    $manifestPath = Join-Path $module.ModuleBase 'PSDataverse.psd1'
    $version = "$($module.Version)"
    if (Test-Path -LiteralPath $manifestPath) {
        $data = Import-PowerShellDataFile -LiteralPath $manifestPath
        $prerelease = if ($data.ContainsKey('PrivateData') -and $data.PrivateData.ContainsKey('PSData') -and $data.PrivateData.PSData.ContainsKey('Prerelease')) { $data.PrivateData.PSData.Prerelease } else { $null }
        $version = if ($prerelease) { "$($data.ModuleVersion)-$prerelease" } else { "$($data.ModuleVersion)" }
    }
    if ($missing) {
        throw "PSDataverse $version at '$($module.ModuleBase)' lacks required capabilities: $($missing -join ', '). Select a build that provides them."
    }
    [pscustomobject]@{
        Version      = $version
        Path         = $module.ModuleBase
        Source       = if ($ModulePath) { 'ModulePath' } else { 'Installed' }
        Capabilities = $capabilities
    }
}

Export-ModuleMember -Function Connect-EquipmentRentalTarget, Invoke-ErWebApi, Get-ErEntityIdFromResponse,
Assert-EquipmentRentalPublisher, Get-EquipmentRentalSolution, Wait-ErAsyncOperation, Get-EquipmentRentalPSDataverseCapability,
Import-EquipmentRentalPSDataverse

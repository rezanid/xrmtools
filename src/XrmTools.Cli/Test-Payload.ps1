param([Parameter(Mandatory)][string]$CliPath)

$ErrorActionPreference = 'Stop'
$cli = (Resolve-Path -LiteralPath $CliPath).Path
$hostPath = Join-Path (Split-Path -Parent $cli) 'dotnet/dotnet.exe'
$dotnet = if (Test-Path -LiteralPath $hostPath) { $hostPath } else { 'dotnet' }
$savedHome = $env:XRMTOOLS_HOME
$savedClient = $env:XRMTOOLS_CLIENT_ID
$savedTenant = $env:XRMTOOLS_TENANT_ID
$testHome = [IO.Directory]::CreateTempSubdirectory('xrmtools-payload-').FullName
$env:XRMTOOLS_HOME = $testHome
$env:XRMTOOLS_CLIENT_ID = $null
$env:XRMTOOLS_TENANT_ID = $null

function Invoke-Cli {
    $result = if ([IO.Path]::GetExtension($cli) -ieq '.dll') { & $dotnet $cli @args } else { & $cli @args }
    if ($LASTEXITCODE -ne 0) { throw "CLI failed ($LASTEXITCODE): $args" }
    return $result
}

try {
    if ((Invoke-Cli --version) -notmatch '^\d+\.\d+\.\d+') { throw 'Missing CLI version' }
    $help = Invoke-Cli --help -f json | ConvertFrom-Json
    if ('sql' -notin $help.resources.name) { throw 'SQL resource missing from discovery' }
    $schema = Invoke-Cli sql run --schema | ConvertFrom-Json
    if ($schema.output.'$defs'.json.type -ne 'array') { throw 'Missing SQL row output schema' }
    Invoke-Cli env add smoke --url https://contoso.crm.dynamics.com --no-login | Out-Null
    Invoke-Cli env use smoke | Out-Null
    if ((Invoke-Cli env list -f table) -notmatch '^\* smoke\s+https://contoso\.crm\.dynamics\.com/') {
        throw 'Selected profile is missing from CLI output'
    }
    $profiles = Invoke-Cli env list -f json --include-meta | ConvertFrom-Json
    if ($profiles.meta.count -ne 1 -or $profiles.data[0].name -ne 'smoke' -or !$profiles.data[0].isCurrent) {
        throw 'Profile envelope is missing data or execution metadata'
    }
    Invoke-Cli env logout | Out-Null
    Invoke-Cli env remove smoke | Out-Null
    if (Invoke-Cli env list -f table) { throw 'Removed profile still appears in CLI output' }
}
finally {
    $env:XRMTOOLS_HOME = $savedHome
    $env:XRMTOOLS_CLIENT_ID = $savedClient
    $env:XRMTOOLS_TENANT_ID = $savedTenant
    $resolvedHome = [IO.Path]::GetFullPath($testHome)
    $expectedParent = [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetFullPath([IO.Path]::GetTempPath()))
    if ([IO.Path]::GetDirectoryName($resolvedHome) -eq $expectedParent -and
        [IO.Path]::GetFileName($resolvedHome).StartsWith('xrmtools-payload-', [StringComparison]::Ordinal)) {
        [IO.Directory]::Delete($resolvedHome, $true)
    }
}

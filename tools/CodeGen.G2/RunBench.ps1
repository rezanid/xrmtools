param(
    [Parameter(Mandatory = $true)][string] $Scratch,
    [Parameter(Mandatory = $true)][string] $FixtureScratch,
    [int] $ColdSamples = 30,
    [int] $WarmSamples = 100,
    [int] $ProfileSamples = 30,
    [string] $PackageCache = $(if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $HOME '.nuget\packages' })
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
if ($ColdSamples -lt 1 -or $WarmSamples -lt 1 -or $ProfileSamples -lt 1) { throw 'Sample counts must be positive.' }
$Scratch = [IO.Path]::GetFullPath($Scratch)
$FixtureScratch = (Resolve-Path $FixtureScratch).Path
$env:NUGET_PACKAGES = (Resolve-Path $PackageCache).Path
New-Item -ItemType Directory -Path $Scratch | Out-Null
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP | Out-Null
$project = Join-Path $PSScriptRoot 'CodeGen.G2.csproj'
$artifacts = Join-Path $Scratch 'build'
$feed = Join-Path $Scratch 'empty-feed'
New-Item -ItemType Directory -Path $feed | Out-Null
dotnet build $project -c Release --artifacts-path $artifacts "-p:RestoreSources=$feed" -p:NuGetAudit=false --nologo -v:quiet
if ($LASTEXITCODE -ne 0) { throw 'Measurement build failed; ensure the required packages are already available locally.' }
$probe = Join-Path $artifacts 'bin\CodeGen.G2\release\XrmTools.CodeGeneration.Measurements.dll'
foreach ($style in @('classic', 'sdk')) {
    $relative = if ($style -eq 'classic') { 'Classic\ClassicPluginsCS13\ClassicPluginsCS13.csproj' } else { 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj' }
    $input = Join-Path (Join-Path $FixtureScratch 'existing') $relative
    foreach ($index in 1..$ColdSamples) {
        & dotnet $probe $input $style 0 | Set-Content -LiteralPath (Join-Path $Scratch "$style-cold-$index.json") -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "Cold probe failed: $style sample $index" }
    }
    foreach ($index in 1..$ProfileSamples) {
        & dotnet $probe $input $style profile | Set-Content -LiteralPath (Join-Path $Scratch "$style-profile-$index.json") -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "Profile failed: $style sample $index" }
    }
    & dotnet $probe $input $style $WarmSamples | Set-Content -LiteralPath (Join-Path $Scratch "$style-warm.json") -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Warm probe failed: $style" }
    Write-Output "$style`: $ColdSamples cold processes; $ProfileSamples phase profiles; $WarmSamples warm updates."
}
Write-Output "Results: $Scratch"

param(
    [Parameter(Mandatory = $true)][string] $Scratch,
    [Parameter(Mandatory = $true)][string] $FixtureScratch,
    [int] $ColdSamples = 30,
    [int] $WarmSamples = 100
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
if ($ColdSamples -lt 1 -or $WarmSamples -lt 1) { throw 'Sample counts must be positive.' }
$Scratch = [IO.Path]::GetFullPath($Scratch)
$FixtureScratch = (Resolve-Path $FixtureScratch).Path
New-Item -ItemType Directory -Path $Scratch | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP | Out-Null
$version = (dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) { throw 'dotnet --version failed.' }
$sdk = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk\$version"
$obj = Join-Path $Scratch 'obj'
Copy-Item -LiteralPath (Join-Path $FixtureScratch 'obj') -Destination $obj -Recurse
$probe = Join-Path $Scratch 'probe'
dotnet build (Join-Path $PSScriptRoot 'CodeGen.G1.csproj') --no-restore -c Release "-p:BaseIntermediateOutputPath=$obj\" -o $probe --nologo
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
foreach ($style in @('classic', 'sdk')) {
    $relative = if ($style -eq 'classic') { 'Classic\ClassicPluginsCS13\ClassicPluginsCS13.csproj' } else { 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj' }
    $project = Join-Path (Join-Path $FixtureScratch 'existing') $relative
    foreach ($index in 1..$ColdSamples) {
        $result = Join-Path $Scratch "$style-cold-$index.json"
        & dotnet (Join-Path $probe 'CodeGen.G1.dll') --g1c $sdk $project cold 0 | Set-Content -LiteralPath $result -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "Cold probe failed: $style sample $index" }
    }
    $result = Join-Path $Scratch "$style-warm.json"
    & dotnet (Join-Path $probe 'CodeGen.G1.dll') --g1c $sdk $project warm $WarmSamples | Set-Content -LiteralPath $result -Encoding utf8
    if ($LASTEXITCODE -ne 0) { throw "Warm probe failed: $style" }
    Write-Output "$style`: $ColdSamples cold processes; $WarmSamples warm updates."
}
Write-Output "Results: $Scratch"

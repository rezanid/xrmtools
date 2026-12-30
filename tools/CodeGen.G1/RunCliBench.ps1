param(
    [Parameter(Mandatory = $true)][string] $Scratch,
    [Parameter(Mandatory = $true)][string] $SourceBuildScratch,
    [int] $Samples = 30
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
if ($Samples -lt 1) { throw 'Samples must be positive.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [IO.Path]::GetFullPath($Scratch)
$SourceBuildScratch = (Resolve-Path $SourceBuildScratch).Path
$revision = (Get-Content -Raw (Join-Path $SourceBuildScratch 'source-revision.txt')).Trim()
git -C $repo diff --quiet $revision HEAD -- src
if ($LASTEXITCODE -ne 0) { throw 'Source build does not match current tracked src.' }
if (@(git -C $repo status --porcelain -- src).Count -ne 0) { throw 'Uncommitted source changes are not represented by the source build.' }
New-Item -ItemType Directory -Path $Scratch | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP | Out-Null
$cliProject = Join-Path $SourceBuildScratch 'src\XrmTools.Cli\Cli\XrmTools.Cli.csproj'
dotnet build $cliProject --no-restore -c Release --nologo -v:quiet
if ($LASTEXITCODE -ne 0) { throw 'Isolated CLI source build failed.' }
$cli = Join-Path $SourceBuildScratch 'src\XrmTools.Cli\Cli\bin\Release\net11.0\xrmtools.dll'
$hookProject = Join-Path $PSScriptRoot 'StartupHook.csproj'
$obj = (Join-Path $Scratch 'obj') + '\'
$hook = Join-Path $Scratch 'hook'
$empty = Join-Path $Scratch 'empty-feed'
New-Item -ItemType Directory -Path $empty | Out-Null
dotnet restore $hookProject "-p:BaseIntermediateOutputPath=$obj" --source $empty
if ($LASTEXITCODE -ne 0) { throw 'Offline startup hook restore failed.' }
dotnet build $hookProject --no-restore -c Release "-p:BaseIntermediateOutputPath=$obj" -o $hook --nologo -v:quiet
if ($LASTEXITCODE -ne 0) { throw 'Startup hook build failed.' }
$timings = @()
foreach ($i in 1..$Samples) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    & dotnet $cli --version | Out-Null
    $timer.Stop()
    if ($LASTEXITCODE -ne 0) { throw "CLI version failed: sample $i" }
    $timings += $timer.Elapsed.TotalMilliseconds
}
$env:DOTNET_STARTUP_HOOKS = Join-Path $hook 'StartupHook.dll'
foreach ($case in @(
    @{ Name = 'version'; Args = @('--version') },
    @{ Name = 'help'; Args = @('--help') },
    @{ Name = 'sql-help'; Args = @('sql', '--help') }
)) {
    $env:XRMTOOLS_G1C_ASSEMBLY_LOG = Join-Path $Scratch "$($case.Name)-assemblies.txt"
    & dotnet $cli @($case.Args) | Out-Null
    if ($LASTEXITCODE -ne 0 -or !(Test-Path $env:XRMTOOLS_G1C_ASSEMBLY_LOG)) { throw "Instrumented CLI failed: $($case.Name)" }
}
Remove-Item Env:\DOTNET_STARTUP_HOOKS
Remove-Item Env:\XRMTOOLS_G1C_ASSEMBLY_LOG
@{ revision = $revision; cli = $cli; versionSamplesMs = $timings } |
    ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $Scratch 'timings.json') -Encoding utf8
Write-Output "Results: $Scratch"

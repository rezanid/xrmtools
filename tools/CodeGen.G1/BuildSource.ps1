param([Parameter(Mandatory = $true)][string] $Scratch)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [IO.Path]::GetFullPath($Scratch)
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
$changes = @(git -C $repo status --porcelain -- src LICENSE.txt)
if ($LASTEXITCODE -ne 0 -or $changes.Count -ne 0) {
    throw 'The source build uses HEAD; commit-free source changes must be copied explicitly instead.'
}
New-Item -ItemType Directory -Path $Scratch | Out-Null
$archive = Join-Path $Scratch 'source.tar'
git -C $repo archive --format=tar "--output=$archive" HEAD src LICENSE.txt
if ($LASTEXITCODE -ne 0) { throw 'Source archive failed.' }
tar -xf $archive -C $Scratch
if ($LASTEXITCODE -ne 0) { throw 'Source extraction failed.' }
$original = Join-Path $repo 'src'
$copy = Join-Path $Scratch 'src'
Get-ChildItem -LiteralPath $original -Filter project.assets.json -File -Recurse |
    Where-Object { $_.Directory.Name -eq 'obj' -and $_.FullName -notmatch '[\\/](bin|node_modules)[\\/]' } |
    ForEach-Object {
        $relative = $_.Directory.FullName.Substring($original.Length).TrimStart('\')
        $destination = Join-Path $copy $relative
        New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Get-ChildItem -LiteralPath $_.Directory.FullName -File |
            Where-Object { $_.Name -eq 'project.assets.json' -or $_.Name -like '*.nuget.g.props' -or
                $_.Name -like '*.nuget.g.targets' -or $_.Name -like '*.nuget.dgspec.json' } |
            Copy-Item -Destination $destination
    }
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
New-Item -ItemType Directory -Force -Path $env:TEMP | Out-Null
$msbuild = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\MSBuild.exe'
if (!(Test-Path -LiteralPath $msbuild)) { throw "MSBuild not found: $msbuild" }
& $msbuild (Join-Path $copy 'Tests\XrmTools.Tests\XrmTools.Tests.csproj') /t:Build `
    /p:Configuration=Release /p:CreateVsixContainer=false /p:GeneratePkgDefFile=false `
    /p:DeployExtension=false /p:Restore=false /m:1 /nologo /verbosity:quiet /consoleloggerparameters:ErrorsOnly
if ($LASTEXITCODE -ne 0) { throw 'Isolated source build failed.' }
git -C $repo rev-parse HEAD | Set-Content -LiteralPath (Join-Path $Scratch 'source-revision.txt')
Write-Output "Source-built test binaries: $(Join-Path $copy 'Tests\XrmTools.Tests\bin\Release\net48')"

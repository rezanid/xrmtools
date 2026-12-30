param([Parameter(Mandatory = $true)][string] $Scratch)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [System.IO.Path]::GetFullPath($Scratch)
$source = Join-Path $repo 'src\Tests\XrmTools.Tests\bin\Release\net48'
if (!(Test-Path (Join-Path $source 'XrmTools.Tests.exe'))) { throw 'Prebuilt Release net48 test binaries are required.' }
$bin = Join-Path $Scratch 'src\Tests\XrmTools.Tests\bin\Release\net48'
$templates = Join-Path $Scratch 'src\XrmTools\CodeGenTemplates'
New-Item -ItemType Directory -Force -Path $bin, (Split-Path $templates) | Out-Null
Copy-Item (Join-Path $source '*') $bin -Recurse
Copy-Item (Join-Path $repo 'src\XrmTools\CodeGenTemplates') $templates -Recurse
$env:XRMTOOLS_HOME = Join-Path $Scratch 'home'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force -Path $env:XRMTOOLS_HOME, $env:TEMP | Out-Null
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
& $csc /nologo /target:exe "/out:$bin\RenderProbe.exe" (Join-Path $PSScriptRoot 'RenderProbe.cs')
if ($LASTEXITCODE -ne 0) { throw 'Render probe compilation failed.' }
Copy-Item (Join-Path $bin 'XrmTools.Tests.exe.config') (Join-Path $bin 'RenderProbe.exe.config')
Write-Output "Prebuilt fixture assembly SHA-256: $((Get-FileHash (Join-Path $source 'XrmTools.Tests.exe') -Algorithm SHA256).Hash)"
& (Join-Path $bin 'RenderProbe.exe') (Join-Path $Scratch 'plugin-output.cs')
if ($LASTEXITCODE -ne 0) { throw 'Render probe failed.' }
Write-Output "Synthetic output: $Scratch\plugin-output.cs"

param(
    [Parameter(Mandatory = $true)][string] $Scratch,
    [Parameter(Mandatory = $true)][string] $FixtureScratch,
    [Parameter(Mandatory = $true)][string] $TestBin,
    [switch] $ProjectOnceOnly
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [IO.Path]::GetFullPath($Scratch)
$FixtureScratch = (Resolve-Path $FixtureScratch).Path
$runner = Join-Path $Scratch 'runner'
New-Item -ItemType Directory -Force -Path $runner | Out-Null
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:TEMP = Join-Path $Scratch 'temp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Path $env:TEMP | Out-Null
Copy-Item (Join-Path $TestBin '*.dll') $runner
Copy-Item (Join-Path $TestBin 'XrmTools.Tests.exe.config') $runner
$csc = Join-Path ${env:ProgramFiles} 'Microsoft Visual Studio\2022\Enterprise\MSBuild\Current\Bin\Roslyn\csc.exe'
if (!(Test-Path $csc)) { throw "VS 2022 compiler not found: $csc" }
$names = @(
    'Microsoft.CodeAnalysis.dll', 'Microsoft.CodeAnalysis.CSharp.dll',
    'Microsoft.CodeAnalysis.Workspaces.dll', 'Microsoft.CodeAnalysis.CSharp.Workspaces.dll',
    'System.Collections.Immutable.dll', 'System.Memory.dll', 'System.Reflection.Metadata.dll',
    'System.Threading.Tasks.Extensions.dll', 'Microsoft.Bcl.AsyncInterfaces.dll', 'System.Composition.Runtime.dll', 'System.Text.Json.dll',
    'Newtonsoft.Json.dll', 'Scriban.dll', 'Humanizer.dll', 'Microsoft.Language.Xml.dll',
    'XrmTools.dll', 'XrmTools.Meta.dll', 'XrmTools.WebApi.dll', 'XrmTools.Core.dll'
)
$refs = @($names | ForEach-Object {
    $path = Join-Path $runner $_
    if (!(Test-Path $path)) { throw "Missing dependency: $path" }
    "/reference:$path"
})
$facade = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8\Facades\netstandard.dll'
$refs += "/reference:$facade", '/reference:System.ComponentModel.Composition.dll',
    '/reference:System.ComponentModel.DataAnnotations.dll', '/reference:System.Xml.Linq.dll', '/reference:System.Net.Http.dll'
& $csc /nologo /langversion:preview /nowarn:0436,8632,8625,1685 /target:exe "/out:$runner\XrmTools.Tests.exe" @refs (Join-Path $PSScriptRoot 'BootstrapProbe.cs')
if ($LASTEXITCODE -ne 0) { throw 'Benchmark runner build failed.' }
foreach ($style in @('classic', 'sdk')) {
    $snapshot = Join-Path $FixtureScratch "existing-$style-snapshot.json"
    $result = Join-Path $Scratch "$style.json"
    $mode = if ($ProjectOnceOnly) { '--g1c-once' } else { '--g1c' }
    & (Join-Path $runner 'XrmTools.Tests.exe') $snapshot (Join-Path $repo 'src\XrmTools\CodeGenTemplates') $result $mode
    if ($LASTEXITCODE -ne 0) { throw "Generation benchmark failed: $style" }
    $data = Get-Content -Raw $result | ConvertFrom-Json
    if ($ProjectOnceOnly) {
        if ($data.repeatedParse.resultHash -ne $data.projectParseOnce.resultHash -or $data.requests -ne 0) {
            throw "Parse-once result or metadata reuse differs: $style"
        }
        Write-Output "$style`: 30 samples each for repeated and project-once parsing."
    } else {
        if ($data.operations.trustedPlugin.resultHash -ne $data.operations.stagedPlugin.resultHash) {
            throw "Trusted and staged representative plugin output differs: $style"
        }
        if ($data.repeatedProjectRequests -ne 0 -or $data.measuredOperationRequests -ne 0) {
            throw "Warm generation unexpectedly requested metadata: $style"
        }
        Write-Output "$style`: 100 samples per renderer; 30 samples per operation."
    }
}
Write-Output "Results: $Scratch"

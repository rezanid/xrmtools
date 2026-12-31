#Requires -Version 7.2
<#
.SYNOPSIS
    Restores, builds, tests and packages the complete Xrm Tools product, then verifies the VSIX.

.DESCRIPTION
    Mirrors the signed CI packaging job locally:
      1. Validates prerequisites (Visual Studio MSBuild >= 18.0 with the .NET SDK resolver, .NET SDK pinned by
         src/XrmTools.Cli/global.json, .NET Framework 4.8 targeting pack, strong-name key).
      2. Restores and builds src/XrmTools.slnx in Release with Visual Studio MSBuild, which
         also publishes the win-x64 and win-arm64 CLI payloads into the VSIX.
      3. Runs the solution test projects (Core, Web API, VSIX, ...) and the CLI test suite.
      4. Inspects the produced VSIX archive: manifests, pkgdefs, assemblies, templates,
         the template wizard's signature and Visual Studio contract versions, and both CLI payloads.
      5. Extracts the CLI payloads from the VSIX and runs the packaged CLI, private backend and
         SQL/FetchXML/OData language-server smoke tests with each bundled .NET runtime.
      6. Optionally (-IncludeLiveTests) runs the read-only live Dataverse suite against the dedicated sandbox
         described in docs/cli-v3/phase-2b-2b.md. It needs the XRMTOOLS_TEST_* user variables and network access.

    Nothing is installed, published or written outside the repository and the user's temp folder.

.EXAMPLE
    pwsh -File tools/Verify-XrmTools.ps1

.EXAMPLE
    pwsh -File tools/Verify-XrmTools.ps1 -NoBuild -SkipTests   # re-inspect an existing VSIX

.EXAMPLE
    pwsh -File tools/Verify-XrmTools.ps1 -NoBuild -SkipTests -IncludeLiveTests   # live sandbox suite only
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$MSBuildPath,
    [switch]$NoBuild,
    [switch]$SkipTests,
    [switch]$IncludeLiveTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$src = Join-Path $repo 'src'
$cliRoot = Join-Path $src 'XrmTools.Cli'
$configuration = 'Release'
$vsixPath = Join-Path $src "XrmTools\bin\$configuration\XrmTools.vsix"
$wizardToken = '26be58bdab7122ab'
if (!$OutputDirectory) { $OutputDirectory = Join-Path $repo 'artifacts\verify' }
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$results = [Collections.Generic.List[object]]::new()
function Invoke-Step([string]$Name, [scriptblock]$Action) {
    Write-Host "`n=== $Name" -ForegroundColor Cyan
    $watch = [Diagnostics.Stopwatch]::StartNew()
    try {
        $detail = & $Action
        $results.Add([pscustomobject]@{ Step = $Name; Status = 'Passed'; Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1); Detail = "$detail" })
    }
    catch {
        $results.Add([pscustomobject]@{ Step = $Name; Status = 'Failed'; Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 1); Detail = $_.Exception.Message })
        Write-Summary
        throw
    }
}

function Write-Summary {
    $results | Format-Table -AutoSize -Wrap | Out-String -Width 220 | Write-Host
    $results | ConvertTo-Json | Set-Content -Encoding utf8 (Join-Path $OutputDirectory 'summary.json')
}

function Assert([bool]$Condition, [string]$Message) { if (!$Condition) { throw $Message } }

function Invoke-Native([string]$File, [string[]]$Arguments, [string]$WorkingDirectory = $repo) {
    Push-Location $WorkingDirectory
    try {
        & $File @Arguments | Out-Host
        if ($LASTEXITCODE -ne 0) { throw "'$([IO.Path]::GetFileName($File)) $($Arguments -join ' ')' failed with exit code $LASTEXITCODE." }
    }
    finally { Pop-Location }
}

#region Prerequisites
$script:msbuild = $null
$script:dotnet = $null
$script:testProjects = @()
Invoke-Step 'Prerequisites' {
    Assert $IsWindows 'Visual Studio extension packaging requires Windows.'
    if ($MSBuildPath) {
        Assert (Test-Path -LiteralPath $MSBuildPath) "MSBuild was not found at '$MSBuildPath'."
        $script:msbuild = (Resolve-Path -LiteralPath $MSBuildPath).Path
    }
    else {
        $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
        Assert (Test-Path -LiteralPath $vswhere) 'vswhere.exe is missing. Install Visual Studio 2026 (18.0) or later, or Build Tools 2026, with the MSBuild and .NET SDK components.'
        $bin = if ([Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64') { 'arm64' } else { 'amd64' }
        $candidates = & $vswhere -latest -prerelease -products * -version '[18.0,' -requires Microsoft.Component.MSBuild Microsoft.NetCore.Component.SDK `
            -find "MSBuild\Current\Bin\$bin\MSBuild.exe"
        if (!$candidates) {
            $candidates = & $vswhere -latest -prerelease -products * -version '[18.0,' -requires Microsoft.Component.MSBuild Microsoft.NetCore.Component.SDK `
                -find 'MSBuild\Current\Bin\amd64\MSBuild.exe'
        }
        Assert ([bool]$candidates) ('No Visual Studio 18.0+ installation with the MSBuild and .NET SDK components was found. Visual Studio 2022 MSBuild (17.x) cannot load the .NET 10/11 SDKs this solution requires. ' +
            'Install Visual Studio 2026 or Build Tools 2026 with components Microsoft.Component.MSBuild and Microsoft.NetCore.Component.SDK, or pass -MSBuildPath.')
        $script:msbuild = @($candidates)[0]
    }
    $msbuildVersion = (& $script:msbuild -nologo -version | Select-Object -Last 1).Trim()
    Assert ([version]$msbuildVersion -ge [version]'18.0') "MSBuild $msbuildVersion is too old; the .NET 10/11 SDKs require Visual Studio 2026 (MSBuild 18.0) or later."
    $resolver = Join-Path ([IO.Path]::GetDirectoryName($script:msbuild)) 'SdkResolvers\Microsoft.DotNet.MSBuildSdkResolver'
    if (!(Test-Path -LiteralPath $resolver)) { $resolver = Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetDirectoryName($script:msbuild))) 'SdkResolvers\Microsoft.DotNet.MSBuildSdkResolver' }
    Assert (Test-Path -LiteralPath $resolver) ("MSBuild at '$($script:msbuild)' has no .NET SDK resolver, so SDK-style projects fail with MSB4236. " +
        'Add the Visual Studio component Microsoft.NetCore.Component.SDK (".NET SDK") to that installation.')

    $script:dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue)?.Source
    Assert ([bool]$script:dotnet) 'The .NET SDK is missing. Install the .NET 11 SDK (see src/XrmTools.Cli/global.json).'
    Push-Location $cliRoot
    try { $sdk = & $script:dotnet --version 2>$null } finally { Pop-Location }
    Assert ($LASTEXITCODE -eq 0 -and $sdk) 'No .NET SDK satisfies src/XrmTools.Cli/global.json. Install the .NET 11.0.1xx SDK.'

    $netfx = Join-Path ${env:ProgramFiles(x86)} 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
    Assert (Test-Path -LiteralPath $netfx) 'The .NET Framework 4.8 targeting pack is missing. Install the Visual Studio component "Microsoft.Net.Component.4.8.TargetingPack".'

    if (!$NoBuild) {
        Assert (Test-Path -LiteralPath (Join-Path $src 'key.snk')) ('src/key.snk is missing. The VSIX build delay-signs the project-template wizard without it, ' +
            'and Visual Studio cannot load a delay-signed wizard. Obtain the private strong-name key from the maintainer ' +
            '(the CI secret STRONG_NAME_KEY_BASE64) and place it at src/key.snk; it is git-ignored. ' +
            'Without the key, run the CI validation build instead: msbuild src/XrmTools.slnx -restore -p:Configuration=Release -p:GeneratePkgDefFile=false -p:CreateVsixContainer=false')
    }

    $script:testProjects = Get-ChildItem -Path (Join-Path $src 'Tests') -Recurse -Filter *.csproj |
        Where-Object { (Get-Content -Raw $_.FullName) -match 'Microsoft\.NET\.Test\.Sdk' } |
        Sort-Object FullName
    "MSBuild $msbuildVersion ($script:msbuild); .NET SDK $sdk"
}
#endregion

#region Build
if (!$NoBuild) {
    Invoke-Step 'Restore and build solution (Release, VSIX)' {
        $log = Join-Path $OutputDirectory 'solution.binlog'
        # The VSIX project publishes both CLI payloads through IncludeCliInVsix.targets during this build.
        Invoke-Native $script:msbuild @((Join-Path $src 'XrmTools.slnx'), '-restore', "-p:Configuration=$configuration",
            '-nologo', '-v:m', '-nr:false', "-bl:$log")
        Assert (Test-Path -LiteralPath $vsixPath) "The build did not produce $vsixPath."
        "VSIX $([math]::Round((Get-Item $vsixPath).Length / 1MB, 1)) MB; log $log"
    }
}
else {
    Assert (Test-Path -LiteralPath $vsixPath) "-NoBuild was specified but $vsixPath does not exist."
}
#endregion

#region Tests
if (!$SkipTests) {
    $testResults = Join-Path $OutputDirectory 'test-results'
    New-Item -ItemType Directory -Force $testResults | Out-Null
    foreach ($project in $script:testProjects) {
        $name = $project.BaseName
        Invoke-Step "Test $name" {
            Invoke-Native $script:dotnet @('test', $project.FullName, '-c', $configuration, '--no-build',
                '--logger', "trx;LogFileName=$name.trx", '--results-directory', $testResults)
            "$testResults\$name.trx"
        }
    }

    Invoke-Step 'Test XrmTools.Cli.Tests' {
        $tests = Join-Path $cliRoot 'Tests\XrmTools.Cli.Tests.csproj'
        Invoke-Native $script:dotnet @('build', $tests, '-c', $configuration, '-nologo', '-v:q') $cliRoot
        $xml = Join-Path $testResults 'XrmTools.Cli.Tests.xml'
        Invoke-Native $script:dotnet @('run', '--project', $tests, '-c', $configuration, '--no-build', '--', '-xml', $xml) $cliRoot
        $assembly = ([xml](Get-Content -Raw $xml)).assemblies.assembly
        Assert ([int]$assembly.failed -eq 0 -and [int]$assembly.errors -eq 0) "CLI tests reported $($assembly.failed) failures and $($assembly.errors) errors."
        "total $($assembly.total), passed $($assembly.passed), skipped $($assembly.skipped)"
    }
}
#endregion

#region VSIX inspection
Add-Type -AssemblyName System.IO.Compression.FileSystem
$extractRoot = Join-Path $OutputDirectory 'vsix'
Invoke-Step 'Inspect VSIX archive' {
    if (Test-Path $extractRoot) { Remove-Item -Recurse -Force $extractRoot }
    [IO.Compression.ZipFile]::ExtractToDirectory($vsixPath, $extractRoot)
    $files = Get-ChildItem -Recurse -File $extractRoot | ForEach-Object { [IO.Path]::GetRelativePath($extractRoot, $_.FullName).Replace('\', '/') }
    $set = [Collections.Generic.HashSet[string]]::new([string[]]$files, [StringComparer]::OrdinalIgnoreCase)

    $required = @(
        'extension.vsixmanifest', 'manifest.json', 'catalog.json', '[Content_Types].xml',
        'XrmTools.dll', 'XrmTools.Core.dll', 'XrmTools.WebApi.dll', 'XrmTools.Meta.dll', 'XrmTools.UI.Controls.dll',
        'XrmTools.pkgdef', 'CdsProject.pkgdef', 'FetchXmlEditor.pkgdef', 'SqlEditor.pkgdef',
        'ProjectTemplates/XrmTools.WebResourceProjectTemplate.dll',
        'ProjectTemplates/CSharp/1033/XrmTools.PluginProjectTemplate/XrmTools.PluginProjectTemplate.vstemplate',
        'ProjectTemplates/JavaScript/1033/XrmTools.WebResourceProjectTemplate/XrmTools.WebResourceProjectTemplate.vstemplate',
        'ItemTemplates/CSharp/1033/XrmTools.PluginItemTemplate/XrmTools.PluginItemTemplate.vstemplate',
        'ItemTemplates/CSharp/1033/XrmTools.FetchXmlItemTemplate/XrmTools.FetchXmlItemTemplate.vstemplate',
        'ItemTemplates/CSharp/1033/XrmTools.CustomApiItemTemplate/XrmTools.CustomApiItemTemplate.vstemplate')
    $missing = $required | Where-Object { !$set.Contains($_) }
    Assert (!$missing) "VSIX is missing: $($missing -join ', ')"
    Assert ([bool]($files | Where-Object { $_ -like 'CodeGenTemplates/*' })) 'VSIX contains no CodeGenTemplates.'

    # The vulnerable in-process renderer is temporary and must be removed before public release.
    $hostScriban = Join-Path $extractRoot 'Scriban.dll'
    Assert (Test-Path -LiteralPath $hostScriban) 'The legacy VSIX Scriban assembly is missing.'
    $hostScribanVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($hostScriban).FileVersion
    Assert ($hostScribanVersion -eq '7.1.0.0') "Unexpected VSIX host Scriban version '$hostScribanVersion'."
    $hostGeneration = $files | Where-Object { $_ -notlike 'cli/*' -and $_ -match '(?i)(^|/)XrmTools\.CodeGeneration\.dll$' }
    Assert (!$hostGeneration) "The CodeGeneration assembly escaped the separate CLI payloads: $($hostGeneration -join ', ')"
    $hostJson = $files | Where-Object { $_ -notlike 'cli/*' -and $_ -match '(?i)(^|/)System\.Text\.Json\.dll$' }
    foreach ($file in $hostJson) {
        $version = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $extractRoot $file)).Version
        Assert ($version.Major -lt 10) "VSIX host asset '$file' unexpectedly contains System.Text.Json $version."
    }
    foreach ($file in 'XrmTools.dll', 'XrmTools.Core.dll', 'XrmTools.WebApi.dll', 'XrmTools.Meta.dll', 'XrmTools.UI.Controls.dll', 'Scriban.dll') {
        $stream = [IO.File]::OpenRead((Join-Path $extractRoot $file))
        try {
            $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
            foreach ($handle in $metadata.AssemblyReferences) {
                $reference = $metadata.GetAssemblyReference($handle)
                $name = $metadata.GetString($reference.Name)
                Assert ($name -ne 'XrmTools.CodeGeneration') "VSIX host assembly '$file' references CodeGeneration."
                Assert ($name -ne 'System.Text.Json' -or $reference.Version.Major -lt 10) "VSIX host assembly '$file' references System.Text.Json $($reference.Version)."
            }
        }
        finally { $stream.Dispose() }
    }

    # Visual Studio owns these contracts; shipping private copies would shadow the IDE's versions.
    $ideOwned = $files | Where-Object { $_ -match '(?i)(^|/)(envdte\d*|Microsoft\.VisualStudio\.(Interop|TemplateWizardInterface|Shell\.15\.0))\.dll$' }
    Assert (!$ideOwned) "VSIX ships Visual Studio-owned assemblies: $($ideOwned -join ', ')"

    $manifest = [xml](Get-Content -Raw (Join-Path $extractRoot 'extension.vsixmanifest'))
    $ns = @{ v = 'http://schemas.microsoft.com/developer/vsx-schema/2011' }
    $targets = Select-Xml -Xml $manifest -XPath '//v:InstallationTarget' -Namespace $ns | ForEach-Object Node
    Assert ([bool]($targets | Where-Object { $_.Version -eq '[17.14,)' })) 'The manifest no longer targets Visual Studio [17.14,).'
    $architectures = $targets.ProductArchitecture | Sort-Object -Unique
    Assert ('amd64' -in $architectures -and 'arm64' -in $architectures) "Manifest architectures are '$($architectures -join ',')'; expected amd64 and arm64."
    foreach ($asset in Select-Xml -Xml $manifest -XPath '//v:Asset' -Namespace $ns | ForEach-Object Node) {
        $path = $asset.Path.Replace('\', '/').TrimEnd('/')
        Assert (!$path.StartsWith('cli/', [StringComparison]::OrdinalIgnoreCase)) "CLI payload '$path' must not be a Visual Studio host asset."
        Assert ($set.Contains($path) -or [bool]($files | Where-Object { $_.StartsWith("$path/", [StringComparison]::OrdinalIgnoreCase) })) "Manifest asset '$($asset.Type)' points to missing '$path'."
    }

    $wizard = Join-Path $extractRoot 'ProjectTemplates\XrmTools.WebResourceProjectTemplate.dll'
    $stream = [IO.File]::OpenRead($wizard)
    try {
        $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
        $signed = $pe.PEHeaders.CorHeader.Flags.HasFlag([Reflection.PortableExecutable.CorFlags]::StrongNameSigned)
        $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        $references = foreach ($handle in $metadata.AssemblyReferences) {
            $reference = $metadata.GetAssemblyReference($handle)
            [pscustomobject]@{ Name = $metadata.GetString($reference.Name); Version = $reference.Version }
        }
    }
    finally { $stream.Dispose() }
    Assert $signed 'The packaged project-template wizard is not fully strong-name signed (delay-signed?).'
    $token = ([Reflection.AssemblyName]::GetAssemblyName($wizard).GetPublicKeyToken() | ForEach-Object { $_.ToString('x2') }) -join ''
    Assert ($token -eq $wizardToken) "Unexpected wizard public-key token '$token'."
    $vsReferences = $references | Where-Object Name -like 'Microsoft.VisualStudio.*'
    Assert ([bool]$vsReferences) 'The wizard has no Visual Studio contract references.'
    $tooNew = $vsReferences | Where-Object { $_.Version.Major -ne 17 }
    Assert (!$tooNew) ("The wizard binds to $(($tooNew | ForEach-Object { "$($_.Name) $($_.Version)" }) -join ', '); " +
        'it must bind to 17.x contracts to load in every supported Visual Studio version.')

    "$($files.Count) files; $($targets.Count) installation targets; wizard binds $(($vsReferences | ForEach-Object { "$($_.Name) $($_.Version)" }) -join ', ')"
}

$runnable = @{ 'win-x64' = $true; 'win-arm64' = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -eq 'Arm64' }
foreach ($rid in 'win-x64', 'win-arm64') {
    Invoke-Step "Inspect CLI payload $rid" {
        $payload = Join-Path $extractRoot "cli\$rid"
        foreach ($file in 'xrmtools.dll', 'xrmtools.deps.json', 'xrmtools.runtimeconfig.json', 'XrmTools.Runtime.dll',
            'XrmTools.Connections.dll', 'XrmTools.CodeGeneration.dll', 'Microsoft.CodeAnalysis.Workspaces.MSBuild.dll',
            'BuildHost-netcore\Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.dll',
            'BuildHost-netcore\Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.runtimeconfig.json',
            'BuildHost-net472\Microsoft.CodeAnalysis.Workspaces.MSBuild.BuildHost.exe',
            'dotnet\dotnet.exe') {
            Assert (Test-Path -LiteralPath (Join-Path $payload $file)) "$rid payload is missing $file."
        }
        Assert (!(Test-Path (Join-Path $payload 'xrmtools.exe'))) "$rid payload must be DLL-only (no apphost)."
        $scriban = Join-Path $payload 'Scriban.dll'
        Assert (Test-Path -LiteralPath $scriban) "$rid payload is missing Scriban.dll."
        $scribanVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($scriban).FileVersion
        Assert ($scribanVersion -eq '7.7.0.0') "$rid payload contains unexpected Scriban version '$scribanVersion'."
        $deps = Get-Content -Raw (Join-Path $payload 'xrmtools.deps.json') | ConvertFrom-Json -AsHashtable
        Assert ($deps.libraries.ContainsKey('Scriban/7.7.0')) "$rid dependency manifest does not select Scriban 7.7.0."
        $runtimeConfig = Get-Content -Raw (Join-Path $payload 'xrmtools.runtimeconfig.json') | ConvertFrom-Json
        $framework = @($runtimeConfig.runtimeOptions.framework ?? $runtimeConfig.runtimeOptions.frameworks)[0]
        $bundled = Join-Path $payload "dotnet\shared\Microsoft.NETCore.App"
        $versions = Get-ChildItem -Directory $bundled | ForEach-Object Name
        Assert ([bool]($versions | Where-Object { $_.Split('.')[0] -eq $framework.version.Split('.')[0] })) "$rid bundles runtime $($versions -join ',') but the CLI requires $($framework.version)."

        $hostStream = [IO.File]::OpenRead((Join-Path $payload 'dotnet\dotnet.exe'))
        try { $machine = [Reflection.PortableExecutable.PEReader]::new($hostStream).PEHeaders.CoffHeader.Machine } finally { $hostStream.Dispose() }
        $expected = if ($rid -eq 'win-x64') { 'Amd64' } else { 'Arm64' }
        Assert ("$machine" -eq $expected) "$rid bundles a $machine dotnet host."
        "runtime $($versions -join ','); host $machine; executable here: $($runnable[$rid])"
    }
}
#endregion

#region Packaged smoke tests
function Start-Cli([string]$Payload, [string]$DataDirectory, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new((Join-Path $Payload 'dotnet\dotnet.exe'))
    $info.ArgumentList.Add((Join-Path $Payload 'xrmtools.dll'))
    foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.UseShellExecute = $false
    $info.Environment['XRMTOOLS_HOME'] = $DataDirectory
    $info.Environment.Remove('XRMTOOLS_CLIENT_ID') | Out-Null
    $info.Environment.Remove('XRMTOOLS_TENANT_ID') | Out-Null
    [Diagnostics.Process]::Start($info)
}

function Stop-Cli([Diagnostics.Process]$Process, [string]$Name) {
    $stderr = $Process.StandardError.ReadToEndAsync()
    $Process.StandardInput.Close()
    if (!$Process.WaitForExit(15000)) { $Process.Kill($true); throw "$Name did not exit after standard input closed." }
    Assert ($Process.ExitCode -eq 0) "$Name exited with $($Process.ExitCode): $($stderr.Result)"
    Assert ([string]::IsNullOrEmpty($stderr.Result)) "$Name wrote to stderr: $($stderr.Result)"
}

function Read-Exactly([IO.Stream]$Stream, [byte[]]$Buffer, [int]$Count, [datetime]$Deadline) {
    $read = 0
    while ($read -lt $Count) {
        $pending = $Stream.ReadAsync($Buffer, $read, $Count - $read)
        $remaining = [int][math]::Max(0, ($Deadline - [datetime]::UtcNow).TotalMilliseconds)
        if (!$pending.Wait($remaining)) { throw 'Timed out waiting for the language server.' }
        if ($pending.Result -le 0) { throw 'The language server closed its output before responding.' }
        $read += $pending.Result
    }
}

function Read-LspMessage([IO.Stream]$Stream, [datetime]$Deadline) {
    $length = -1
    $one = [byte[]]::new(1)
    while ($true) {
        $line = [Text.StringBuilder]::new()
        while ($true) {
            Read-Exactly $Stream $one 1 $Deadline
            if ($one[0] -eq 10) { break }
            if ($one[0] -ne 13) { [void]$line.Append([char]$one[0]) }
        }
        if ($line.Length -eq 0) { break }
        if ($line.ToString() -match '^Content-Length:\s*(\d+)$') { $length = [int]$Matches[1] }
    }
    Assert ($length -ge 0) 'The language server sent a message without Content-Length.'
    $buffer = [byte[]]::new($length)
    Read-Exactly $Stream $buffer $length $Deadline
    [Text.Encoding]::UTF8.GetString($buffer) | ConvertFrom-Json
}

foreach ($rid in 'win-x64', 'win-arm64') {
    if (!$runnable[$rid]) {
        $results.Add([pscustomobject]@{ Step = "Smoke $rid"; Status = 'Not run'; Seconds = 0
            Detail = "This $([Runtime.InteropServices.RuntimeInformation]::OSArchitecture) machine cannot execute $rid binaries; run this script on Windows ARM64 to execute that payload." })
        Write-Warning "Skipping $rid execution: requires a Windows ARM64 machine. The payload was verified structurally."
        continue
    }
    $payload = Join-Path $extractRoot "cli\$rid"
    Invoke-Step "Smoke $rid CLI" {
        & (Join-Path $cliRoot 'Test-Payload.ps1') -CliPath (Join-Path $payload 'xrmtools.dll') | Out-Host
        'version, discovery, schema and offline profile lifecycle'
    }
    Invoke-Step "Smoke $rid backend" {
        $data = [IO.Directory]::CreateTempSubdirectory('xrmtools-verify-').FullName
        try {
            $process = Start-Cli $payload $data @('backend', 'serve')
            function Send-Backend([hashtable]$Request) {
                $Request.id = [guid]::NewGuid()
                $process.StandardInput.WriteLine(($Request | ConvertTo-Json -Compress))
                $process.StandardInput.Flush()
                $line = $process.StandardOutput.ReadLineAsync()
                Assert $line.Wait(15000) "The backend did not answer $($Request.operation)."
                $reply = $line.Result | ConvertFrom-Json
                Assert ($reply.id -eq $Request.id) "Mismatched backend reply: $($line.Result)"
                $reply
            }
            # A host from another release must fail closed with an actionable message, before any profile access.
            $early = Send-Backend @{ operation = 'profiles.list' }
            Assert ($early.kind -eq 'error' -and $early.code -eq 'protocolMismatch' -and $early.version -eq 2) "Unexpected pre-handshake reply: $($early | ConvertTo-Json -Compress)"
            $old = Send-Backend @{ operation = 'hello'; version = 1 }
            Assert ($old.code -eq 'protocolMismatch') "A version 1 host was accepted: $($old | ConvertTo-Json -Compress)"
            $reply = Send-Backend @{ operation = 'hello'; version = 2 }
            Assert ($reply.kind -eq 'complete' -and $reply.version -eq 2) "Unexpected backend hello reply: $($reply | ConvertTo-Json -Compress)"
            $catalog = Send-Backend @{ operation = 'profiles.list' }
            Assert ($catalog.kind -eq 'complete' -and $null -ne $catalog.catalog) "Unexpected catalog reply: $($catalog | ConvertTo-Json -Compress)"
            Stop-Cli $process 'backend serve'
            "hello -> protocol version $($reply.version); mismatched hosts rejected"
        }
        finally { Remove-Item -Recurse -Force $data -ErrorAction SilentlyContinue }
    }
    foreach ($language in 'sql', 'fetchxml', 'odata') {
        Invoke-Step "Smoke $rid $language LSP" {
            $data = [IO.Directory]::CreateTempSubdirectory('xrmtools-verify-').FullName
            try {
                $process = Start-Cli $payload $data @($language, 'lsp', '--stdio')
                $body = [Text.Encoding]::UTF8.GetBytes('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":null,"capabilities":{}}}')
                $header = [Text.Encoding]::ASCII.GetBytes("Content-Length: $($body.Length)`r`n`r`n")
                $process.StandardInput.BaseStream.Write($header, 0, $header.Length)
                $process.StandardInput.BaseStream.Write($body, 0, $body.Length)
                $process.StandardInput.BaseStream.Flush()
                $deadline = [datetime]::UtcNow.AddSeconds(15)
                $response = $null
                for ($i = 0; $i -lt 20 -and !$response; $i++) {
                    $message = Read-LspMessage $process.StandardOutput.BaseStream $deadline
                    if ($message.PSObject.Properties['id'] -and $message.id -eq 1) { $response = $message }
                }
                Assert ($null -ne $response) "The $language language server did not answer initialize."
                Assert ($null -ne $response.result.capabilities) "The $language initialize response has no capabilities: $($response | ConvertTo-Json -Compress -Depth 4)"
                Stop-Cli $process "$language lsp"
                "initialize -> $(@($response.result.capabilities.PSObject.Properties).Count) capabilities"
            }
            finally { Remove-Item -Recurse -Force $data -ErrorAction SilentlyContinue }
        }
    }
}
#endregion

#region Live Dataverse tests (opt-in)
if ($IncludeLiveTests) {
    Invoke-Step 'Live Dataverse tests (read-only sandbox)' {
        $missing = foreach ($name in 'XRMTOOLS_TEST_CLIENT_ID', 'XRMTOOLS_TEST_TENANT_ID', 'XRMTOOLS_TEST_CLIENT_SECRET') {
            if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name)) -and
                [string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($name, 'User'))) { $name }
        }
        Assert (!$missing) "Live tests need these user environment variables: $($missing -join ', '). See docs/cli-v3/phase-2b-2b.md."
        $tests = Join-Path $cliRoot 'LiveTests\XrmTools.Cli.LiveTests.csproj'
        Invoke-Native $script:dotnet @('build', $tests, '-c', $configuration, '-nologo', '-v:q') $cliRoot
        $liveResults = Join-Path $OutputDirectory 'live'
        New-Item -ItemType Directory -Force $liveResults | Out-Null
        $xml = Join-Path $liveResults 'XrmTools.Cli.LiveTests.xml'
        $metrics = Join-Path $liveResults 'metrics.jsonl'
        Remove-Item -LiteralPath $xml, $metrics -ErrorAction SilentlyContinue
        $previous = $env:XRMTOOLS_LIVE_TESTS, $env:XRMTOOLS_LIVE_METRICS
        try {
            # The test fixture loads the credentials from the user scope itself; their values never pass through this script.
            $env:XRMTOOLS_LIVE_TESTS = '1'
            $env:XRMTOOLS_LIVE_METRICS = $metrics
            Invoke-Native $script:dotnet @('run', '--project', $tests, '-c', $configuration, '--no-build', '--', '-xml', $xml) $cliRoot
        }
        finally { $env:XRMTOOLS_LIVE_TESTS, $env:XRMTOOLS_LIVE_METRICS = $previous }
        $assembly = ([xml](Get-Content -Raw $xml)).assemblies.assembly
        Assert ([int]$assembly.failed -eq 0 -and [int]$assembly.errors -eq 0 -and [int]$assembly.skipped -eq 0) (
            "Live tests reported $($assembly.failed) failures, $($assembly.errors) errors and $($assembly.skipped) skips.")
        "total $($assembly.total), passed $($assembly.passed); metrics $metrics"
    }
}
#endregion

Write-Summary
$notRun = @($results | Where-Object Status -eq 'Not run')
if ($notRun) { Write-Warning "Verification passed with $($notRun.Count) step(s) not executable on this machine; see summary." }
else { Write-Host 'Verification passed.' -ForegroundColor Green }

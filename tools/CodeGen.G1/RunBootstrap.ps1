param(
    [Parameter(Mandatory = $true)][string] $Scratch,
    [string] $TestBin,
    [switch] $UseBuiltImplementations,
    [switch] $RecordOnly
)
$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) { throw "Scratch directory must not already exist: $Scratch" }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [System.IO.Path]::GetFullPath($Scratch)
$runner = Join-Path $Scratch 'runner'
New-Item -ItemType Directory -Force -Path $runner | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:NUGET_PACKAGES = Join-Path $Scratch 'probe-packages'
$sdkVersion = (dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) { throw 'dotnet --version failed.' }
$sdk = Join-Path (Split-Path (Get-Command dotnet).Source) "sdk\$sdkVersion"
$project = Join-Path $PSScriptRoot 'CodeGen.G1.csproj'
$obj = (Join-Path $Scratch 'obj') + '\'
$probe = Join-Path $Scratch 'probe'
dotnet restore $project "-p:BaseIntermediateOutputPath=$obj" --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'Snapshot probe restore failed.' }
dotnet build $project --no-restore -c Release "-p:BaseIntermediateOutputPath=$obj" -o $probe --nologo
if ($LASTEXITCODE -ne 0) { throw 'Snapshot probe build failed.' }
Remove-Item Env:\NUGET_PACKAGES

if (!$TestBin) { $TestBin = Join-Path $repo 'src\Tests\XrmTools.Tests\bin\Release\net48' }
if (!(Test-Path (Join-Path $testBin 'XrmTools.dll'))) { throw 'Prebuilt net48 VSIX test dependencies are required.' }
Copy-Item (Join-Path $testBin '*.dll') $runner
Copy-Item (Join-Path $testBin 'XrmTools.Tests.exe.config') $runner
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
$files = @((Join-Path $PSScriptRoot 'BootstrapProbe.cs'))
if (!$UseBuiltImplementations) { $files += @(
    (Join-Path $repo 'src\XrmTools\Analyzers\CSharpXrmMetaParser.cs'),
    (Join-Path $repo 'src\XrmTools\Analyzers\CSharpXrmMetaDataService.cs'),
    (Join-Path $repo 'src\XrmTools\Analyzers\CSharpDependencyAnalyzer.cs'),
    (Join-Path $repo 'src\XrmTools\Analyzers\DependencyPreparation.cs'),
    (Join-Path $repo 'src\XrmTools\Xrm\Generators\TemplatedCodeGenerator.cs')
) }
& $csc /nologo /langversion:preview /nowarn:0436,8632,8625,1685 /target:exe "/out:$runner\XrmTools.Tests.exe" @refs @files
if ($LASTEXITCODE -ne 0) { throw 'Source-linked runner build failed.' }
Get-FileHash (Join-Path $runner 'XrmTools.dll') -Algorithm SHA256 | Select-Object Path, Hash

Copy-Item (Join-Path $repo 'src\Directory.Build.props') (Join-Path $Scratch 'Directory.Build.props')
foreach ($variant in @('existing', 'missing', 'stale')) {
    Copy-Item (Join-Path $repo 'src\Testbed') (Join-Path $Scratch $variant) -Recurse
    foreach ($style in @('classic', 'sdk')) {
        $relative = if ($style -eq 'classic') { 'Classic\ClassicPluginsCS13' } else { 'SdkStyle\SdkPluginsCS10' }
        $dir = Join-Path (Join-Path $Scratch $variant) $relative
        $namespace = if ($style -eq 'classic') { 'XrmGenTest' } else { 'SdkPluginsCS10' }
        $api = @'
using System;
using System.Collections.Generic;
using Microsoft.Xrm.Sdk;
using XrmTools.Meta.Attributes;
namespace __NAMESPACE__
{
    [Plugin, CustomApi("g1_Bootstrap")]
    public partial class G1Api : IPlugin
    {
        [Dependency] public Account CurrentAccount => throw new InvalidOperationException();
        public void Execute(IServiceProvider serviceProvider) { }
        [CustomApiRequest] public class Request
        {
            public Account EntityInput { get; set; }
            public IEnumerable<Account> Many { get; set; }
            public Account.Meta.OptionSets.Category Choice { get; set; }
        }
        [CustomApiResponse] public class Response
        {
            public Account EntityOutput { get; set; }
            public IEnumerable<Account> ManyOutput { get; set; }
            public Account.Meta.OptionSets.Category ChoiceOutput { get; set; }
        }
    }
}
'@.Replace('__NAMESPACE__', $namespace)
        if ($style -eq 'sdk') {
            $api = $api.Replace('public void Execute(IServiceProvider serviceProvider) { }',
                "public Plugin1.CreateAccountEntity OrdinaryReference => null;`r`n        public void Execute(IServiceProvider serviceProvider) { }")
        }
        [IO.File]::WriteAllText((Join-Path $dir 'G1Api.cs'), $api)
        $entity = @'
using Microsoft.Xrm.Sdk;
using XrmTools.Meta.Attributes;
using __NAMESPACE__;
[assembly: Entity("lead", BaseType = typeof(BaseEntity<Account>))]
__BASE__
'@.Replace('__NAMESPACE__', $namespace)
        $base = if ($style -eq 'sdk') { 'namespace SdkPluginsCS10 { public class BaseEntity<T> : Entity where T : Entity { public BaseEntity(string n) : base(n) {} public BaseEntity(string n, System.Guid id) : base(n, id) {} public BaseEntity(string n, string key, object value) : base(n, key, value) {} public BaseEntity(string n, KeyAttributeCollection keys) : base(n, keys) {} } }' } else { '' }
        [IO.File]::WriteAllText((Join-Path $dir 'Entities2.cs'), $entity.Replace('__BASE__', $base))
        if ($style -eq 'classic') {
            $projectPath = Join-Path $dir 'ClassicPluginsCS13.csproj'
            $xml = [IO.File]::ReadAllText($projectPath)
            $xml = $xml.Replace('</Project>', '<ItemGroup><Compile Include="G1Api.cs" /><Compile Include="Entities2.cs" /></ItemGroup></Project>')
            [IO.File]::WriteAllText($projectPath, $xml)
            $generatedEntity = Join-Path $dir 'Entities.Generated.cs'
        } else {
            $projectPath = Join-Path $dir 'SdkPluginsCS10.csproj'
            $entityPath = Join-Path $dir 'Entities.cs'
            $text = [IO.File]::ReadAllText($entityPath)
            $text = $text.Replace('using XrmTools.Meta.Attributes;', "using XrmTools.Meta.Attributes;`r`nusing SdkPluginsCS10;")
            $text = $text.Replace('[assembly: Entity("account")]', '[assembly: Entity("account", BaseType = typeof(BaseEntity<Account>))]')
            [IO.File]::WriteAllText($entityPath, $text)
            $pluginPath = Join-Path $dir 'Plugin1.cs'
            $text = [IO.File]::ReadAllText($pluginPath)
            $text = $text.Replace('// TODO: Implement your custom business logic', 'var generatedTarget = Target;')
            [IO.File]::WriteAllText($pluginPath, $text)
            $generatedPlugin = Join-Path $dir 'Plugin1.g.cs'
            $text = [IO.File]::ReadAllText($generatedPlugin)
            $updated = $text.Replace('TargetAccount', 'CreateAccountEntity')
            if ($text -eq $updated) { throw 'SDK generated target type was not found.' }
            [IO.File]::WriteAllText($generatedPlugin, $updated)
            $generatedEntity = Join-Path $dir 'Entities.g.cs'
        }
        if ($variant -eq 'stale') {
            $text = [IO.File]::ReadAllText($generatedEntity)
            $stale = $text.Replace('[EnumMember] PreferredCustomer = 1,', '[EnumMember] PreferredCustomer = 99,')
            if ($text -eq $stale) { throw "Stale enum not found in $generatedEntity" }
            [IO.File]::WriteAllText($generatedEntity, $stale)
        }
        if ($variant -eq 'missing') {
            $generated = @(Get-ChildItem -LiteralPath $dir -File -Recurse | Where-Object {
                $_.Name -match '\.g\.cs$|\.generated\.cs$' -or $_.Name -eq 'GlobalOptionSets.cs'
            } | Where-Object { $_.FullName -notmatch '[\\/]obj[\\/]|[\\/]bin[\\/]' })
            foreach ($file in $generated) { Remove-Item -LiteralPath $file.FullName }
        }
        $owned = @(Get-ChildItem -LiteralPath $dir -File -Recurse | Where-Object {
            ($_.Name -match '\.g\.cs$|\.generated\.cs$' -or $_.Name -eq 'GlobalOptionSets.cs') -and
            $_.FullName -notmatch '[\\/]obj[\\/]|[\\/]bin[\\/]'
        })
        foreach ($file in $owned) {
            $text = [IO.File]::ReadAllText($file.FullName)
            [IO.File]::WriteAllText($file.FullName, "// XrmTools.G1 fixture-owned`r`n$text")
        }
        $snapshot = Join-Path $Scratch "$variant-$style-snapshot.json"
        & dotnet (Join-Path $probe 'CodeGen.G1.dll') --snapshot $sdk $projectPath $snapshot
        if ($LASTEXITCODE -ne 0) { throw "Snapshot failed: $projectPath" }
        $result = Join-Path $Scratch "$variant-$style-result.json"
        & (Join-Path $runner 'XrmTools.Tests.exe') $snapshot (Join-Path $repo 'src\XrmTools\CodeGenTemplates') $result
        if ($LASTEXITCODE -ne 0) { throw "Bootstrap runner failed: $variant $style" }
        $data = Get-Content -LiteralPath $result -Raw | ConvertFrom-Json
        $expectedRequests = if ($style -eq 'classic') { @('account', 'annotation', 'attachment', 'contact', 'lead') } else { @('account', 'lead') }
        $actualRequests = @($data.metadataRequests | Sort-Object)
        if (($actualRequests -join ',') -ne ($expectedRequests -join ',')) {
            throw "Unexpected metadata request sequence for $variant $style`: $($data.metadataRequests -join ',')"
        }
        if ($data.trustedReuse.metadataRequests -ne 0 -or $data.trustedReuse.metadataLookups -ne 0 -or $data.trustedReuse.renders -ne 0) {
            throw "Trusted in-memory reuse repeated metadata or rendering for $variant $style."
        }
        if ($variant -ne 'missing' -and $data.initial.errors -ne 0) { throw "Expected compilable $variant $style fixture." }
        if ($variant -eq 'missing' -and $data.initial.errors -eq 0) { throw "Missing $style fixture did not exercise bootstrap errors." }
        if ($data.finalErrors.Count -ne 0) { throw "Regenerated $variant $style fixture has compilation errors: $($data.finalErrors -join '; ')" }
        if (!$data.emitSuccess -or $data.emittedBytes -le 0) { throw "Regenerated $variant $style fixture did not emit: $($data.emitErrors -join '; ')" }
        $requestTypes = @{}
        foreach ($field in $data.staged.request) { $requestTypes[$field.Name] = $field.type }
        $responseTypes = @{}
        foreach ($field in $data.staged.response) { $responseTypes[$field.Name] = $field.type }
        if ($requestTypes.EntityInput -ne 'Entity' -or $requestTypes.Many -ne 'EntityCollection' -or $requestTypes.Choice -ne 'Picklist' -or
            $responseTypes.EntityOutput -ne 'Entity' -or $responseTypes.ManyOutput -ne 'EntityCollection' -or $responseTypes.ChoiceOutput -ne 'Picklist' -or
            !$data.staged.renderedEntityBranch -or !$data.staged.renderedChoiceAsPicklist) {
            throw "Staged $variant $style API types or renderer branches are incorrect."
        }
        $schema = $data.staged.choiceSchema | ConvertFrom-Json
        if ($null -eq $schema -or $schema.enum[0] -ne 1 -or $schema.enum[1] -ne 2) {
            throw "Staged $variant $style choice schema is incorrect."
        }
        if ($variant -eq 'stale') {
            $oldSchema = $data.initial.choiceSchema | ConvertFrom-Json
            if ($null -eq $oldSchema -or $oldSchema.enum[0] -ne 99) { throw "Stale $style fixture did not expose old metadata." }
        }
        $request = ($data.initial.request | ForEach-Object { "$($_.Name)=$($_.type)" }) -join ','
        $staged = ($data.staged.request | ForEach-Object { "$($_.Name)=$($_.type)" }) -join ','
        $samePlugin = $data.initial.representativePluginHash -eq $data.staged.representativePluginHash
        if (!$samePlugin) { throw "Representative plugin output changed unexpectedly for $variant $style." }
        if ($UseBuiltImplementations -and !$RecordOnly) {
            $golden = Get-Content -Raw (Join-Path $PSScriptRoot 'BootstrapGolden.json') | ConvertFrom-Json -AsHashtable
            $outputDirectory = Join-Path $Scratch "$variant-$style-result-outputs"
            $outputs = @(Get-ChildItem -LiteralPath $outputDirectory -File)
            $expected = @($golden.Keys | Where-Object { $_.StartsWith("$style/") })
            if ($outputs.Count -ne $expected.Count) { throw "Unexpected output count for $variant $style." }
            foreach ($output in $outputs) {
                $key = "$style/$($output.Name)"
                $hash = (Get-FileHash -LiteralPath $output.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
                if (!$golden.ContainsKey($key) -or $golden[$key] -ne $hash) { throw "Golden mismatch: $variant $key" }
            }
        }
        "$variant $style initial=[$request] staged=[$staged] finalErrors=$($data.finalErrors.Count) stage_ms=$([math]::Round($data.timingMs.entityParseAndRender + $data.timingMs.compilationUpdate, 2))"
    }
}
if ($UseBuiltImplementations) {
    $cases = @(
        @{ Name = 'generic'; Document = 'G1Api.cs'; Old = 'Account EntityInput'; New = 'IEnumerable<MissingEntity> EntityInput'; Error = 'Unresolved generation-relevant property' },
        @{ Name = 'array'; Document = 'G1Api.cs'; Old = 'Account EntityOutput'; New = 'MissingEntity[] EntityOutput'; Error = 'Unresolved generation-relevant property' },
        @{ Name = 'dependency'; Document = 'G1Api.cs'; Old = 'Account CurrentAccount'; New = 'MissingEntity CurrentAccount'; Error = 'Unresolved generation-relevant property' },
        @{ Name = 'entity-base'; Document = 'Entities2.cs'; Old = 'BaseEntity<Account>'; New = 'BaseEntity<MissingEntity>'; Error = 'Unresolved entity attribute type' },
        @{ Name = 'producer-dependency'; Document = 'Plugin1.cs'; Old = '__APPEND__'; Error = 'Unresolved generation-relevant property'; New = @'
namespace SdkPluginsCS10 {
    [XrmTools.Meta.Attributes.Plugin]
    public partial class DependentProducer : Microsoft.Xrm.Sdk.IPlugin {
        [XrmTools.Meta.Attributes.Dependency]
        public Plugin1.CreateAccountEntity ProducerType => throw new System.InvalidOperationException();
        public void Execute(System.IServiceProvider provider) { }
    }
}
'@ },
        @{ Name = 'producer-bound'; Variant = 'existing'; Document = 'Plugin1.cs'; Old = '__APPEND__'; Error = 'Unsupported plugin-generated nested dependency'; New = @'
namespace SdkPluginsCS10 {
    [XrmTools.Meta.Attributes.Plugin]
    public partial class BoundProducer : Microsoft.Xrm.Sdk.IPlugin {
        [XrmTools.Meta.Attributes.Dependency]
        public Plugin1.CreateAccountEntity ProducerType => throw new System.InvalidOperationException();
        public void Execute(System.IServiceProvider provider) { }
    }
}
'@ },
        @{ Name = 'concrete-di-cycle'; Document = 'Plugin1.cs'; Old = '__APPEND__'; Error = 'Circular concrete constructor dependency'; New = @'
namespace SdkPluginsCS10 {
    public class DirectA { public DirectA(DirectB value) {} }
    public class DirectB { public DirectB(DirectA value) {} }
    [XrmTools.Meta.Attributes.Plugin]
    public partial class DirectCyclePlugin : Microsoft.Xrm.Sdk.IPlugin {
        [XrmTools.Meta.Attributes.Dependency] public DirectA Value => throw new System.InvalidOperationException();
        public void Execute(System.IServiceProvider provider) { }
    }
}
'@ },
        @{ Name = 'producer-cycle'; Document = 'Plugin1.cs'; Old = '__APPEND__'; Error = 'Unresolved generation-relevant property'; New = @'
namespace SdkPluginsCS10 {
    [XrmTools.Meta.Attributes.Plugin]
    [XrmTools.Meta.Attributes.Step("Create", "account", "name", XrmTools.Meta.Attributes.Stages.PostOperation, XrmTools.Meta.Attributes.ExecutionMode.Asynchronous)]
    public partial class CycleA : Microsoft.Xrm.Sdk.IPlugin {
        [XrmTools.Meta.Attributes.Dependency] public CycleB.CreateAccountEntity Other => throw new System.InvalidOperationException();
        public void Execute(System.IServiceProvider provider) { }
    }
    [XrmTools.Meta.Attributes.Plugin]
    [XrmTools.Meta.Attributes.Step("Create", "account", "name", XrmTools.Meta.Attributes.Stages.PostOperation, XrmTools.Meta.Attributes.ExecutionMode.Asynchronous)]
    public partial class CycleB : Microsoft.Xrm.Sdk.IPlugin {
        [XrmTools.Meta.Attributes.Dependency] public CycleA.CreateAccountEntity Other => throw new System.InvalidOperationException();
        public void Execute(System.IServiceProvider provider) { }
    }
}
'@ }
    )
    foreach ($case in $cases) {
        $variant = if ($case.Variant) { $case.Variant } else { 'missing' }
        $snapshotData = Get-Content -Raw (Join-Path $Scratch "$variant-sdk-snapshot.json") | ConvertFrom-Json
        $document = $snapshotData.Documents | Where-Object Name -eq $case.Document
        if ($case.Old -eq '__APPEND__') { $document.Text += "`r`n" + $case.New }
        else {
            if (!$document.Text.Contains($case.Old)) { throw "Negative fixture not found: $($case.Name)" }
            $document.Text = $document.Text.Replace($case.Old, $case.New)
        }
        $snapshot = Join-Path $Scratch "negative-$($case.Name)-snapshot.json"
        $result = Join-Path $Scratch "negative-$($case.Name)-result.json"
        $snapshotData | ConvertTo-Json -Depth 100 -Compress | Set-Content -LiteralPath $snapshot -Encoding utf8
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = Join-Path $runner 'XrmTools.Tests.exe'
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.ArgumentList.Add($snapshot)
        $start.ArgumentList.Add((Join-Path $repo 'src\XrmTools\CodeGenTemplates'))
        $start.ArgumentList.Add($result)
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(30000)) {
            Stop-Process -Id $process.Id -Force
            throw "Negative fixture timed out: $($case.Name)"
        }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        $exitCode = $process.ExitCode
        $process.Dispose()
        if ($exitCode -eq 0 -or !$output.Contains($case.Error) -or (Test-Path -LiteralPath $result)) {
            throw "Negative fixture did not produce the expected diagnostic: $($case.Name)`n$output"
        }
        "negative $($case.Name): expected diagnostic"
    }
    foreach ($case in @(
        @{ Name = 'producer-cycle'; Type = 'SdkPluginsCS10.CycleA'; Expected = 'dependency analyzer returned 0' },
        @{ Name = 'concrete-di-cycle'; Type = 'SdkPluginsCS10.DirectCyclePlugin'; Expected = 'DirectA(SdkPluginsCS10.DirectB)' }
    )) {
        $start = [Diagnostics.ProcessStartInfo]::new()
        $start.FileName = Join-Path $runner 'XrmTools.Tests.exe'
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        foreach ($arg in @((Join-Path $Scratch "negative-$($case.Name)-snapshot.json"),
            (Join-Path $repo 'src\XrmTools\CodeGenTemplates'), (Join-Path $Scratch 'trace-result.json'), $case.Type)) {
            $start.ArgumentList.Add($arg)
        }
        $process = [Diagnostics.Process]::Start($start)
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit(20000)) {
            Stop-Process -Id $process.Id -Force
            throw "Parser trace timed out: $($case.Name)"
        }
        $output = $stdout.GetAwaiter().GetResult() + $stderr.GetAwaiter().GetResult()
        $process.Dispose()
        if (!$output.Contains($case.Expected) -or !$output.Contains('trace: project parser returned')) {
            throw "Unexpected parser trace: $($case.Name)`n$output"
        }
        "trace $($case.Name): analyzer and project parser returned"
    }
}
Write-Output "Results: $Scratch"

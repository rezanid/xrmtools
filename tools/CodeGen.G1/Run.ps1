param(
    [Parameter(Mandatory = $true)]
    [string] $Scratch,
    [int] $Samples = 3
)

$ErrorActionPreference = 'Stop'
if (Test-Path -LiteralPath $Scratch) {
    throw "Scratch directory must not already exist: $Scratch"
}
if ($Samples -lt 1) { throw 'Samples must be positive.' }
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$Scratch = [System.IO.Path]::GetFullPath($Scratch)
New-Item -ItemType Directory -Path $Scratch | Out-Null
$env:DOTNET_CLI_HOME = Join-Path $Scratch 'dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:XRMTOOLS_HOME = Join-Path $Scratch 'xrmtools-home'
$env:NUGET_PACKAGES = Join-Path $Scratch 'probe-packages'
$sdkVersion = (dotnet --version).Trim()
if ($LASTEXITCODE -ne 0) { throw 'dotnet --version failed.' }
$dotnetRoot = Split-Path (Get-Command dotnet).Source
$sdk = Join-Path $dotnetRoot "sdk\$sdkVersion"
if (!(Test-Path (Join-Path $sdk 'DotnetTools\dotnet-format\Microsoft.CodeAnalysis.Workspaces.MSBuild.dll'))) {
    throw "This experiment needs dotnet-format in SDK $sdkVersion."
}
$project = Join-Path $PSScriptRoot 'CodeGen.G1.csproj'
$obj = (Join-Path $Scratch 'obj') + '\'
$probe = Join-Path $Scratch 'probe'
dotnet restore $project "-p:BaseIntermediateOutputPath=$obj" --ignore-failed-sources
if ($LASTEXITCODE -ne 0) { throw 'Probe restore failed.' }
dotnet build $project --no-restore -c Release "-p:BaseIntermediateOutputPath=$obj" -o $probe --nologo
if ($LASTEXITCODE -ne 0) { throw 'Probe build failed.' }
Remove-Item Env:\NUGET_PACKAGES

Copy-Item (Join-Path $repo 'src\Directory.Build.props') (Join-Path $Scratch 'Directory.Build.props')
foreach ($variant in @('baseline', 'missing', 'stale', 'directory', 'override')) {
    Copy-Item (Join-Path $repo 'src\Testbed') (Join-Path $Scratch $variant) -Recurse
}
foreach ($variant in @('directory', 'override')) {
    $props = @'
<Project>
  <Import Project="..\Directory.Build.props" />
  <PropertyGroup>
    <DefineConstants>$(DefineConstants);G1_FROM_DIRECTORY</DefineConstants>
    <Nullable>enable</Nullable>
    <XrmToolsMetaAttributesUsePublicAccessibility>true</XrmToolsMetaAttributesUsePublicAccessibility>
  </PropertyGroup>
</Project>
'@
    [System.IO.File]::WriteAllText((Join-Path $Scratch "$variant\Directory.Build.props"), $props)
    $source = @'
#if G1_FROM_DIRECTORY
namespace G1Conditional { public class TrueBranch { } }
#endif
'@
    [System.IO.File]::WriteAllText((Join-Path $Scratch "$variant\SdkStyle\SdkPluginsCS10\G1Conditional.cs"), $source)
}
$overridePath = Join-Path $Scratch 'override\SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj'
$overrideProject = [System.IO.File]::ReadAllText($overridePath)
$propertyGroup = $overrideProject.IndexOf('<PropertyGroup>')
if ($propertyGroup -lt 0) { throw 'SDK fixture property group not found.' }
$overrideProject = $overrideProject.Insert($propertyGroup + '<PropertyGroup>'.Length, '<Nullable>disable</Nullable><XrmToolsMetaAttributesUsePublicAccessibility>false</XrmToolsMetaAttributesUsePublicAccessibility>')
[System.IO.File]::WriteAllText($overridePath, $overrideProject, [System.Text.UTF8Encoding]::new($false))
Remove-Item -LiteralPath @(
    (Join-Path $Scratch 'missing\Classic\ClassicPluginsCS13\Entities.Generated.cs'),
    (Join-Path $Scratch 'missing\Classic\ClassicPluginsCS13\ContactGreetingPlugin1.g.cs'),
    (Join-Path $Scratch 'missing\SdkStyle\SdkPluginsCS10\Entities.g.cs'),
    (Join-Path $Scratch 'missing\SdkStyle\SdkPluginsCS10\Plugin1.g.cs')
)
$stalePath = Join-Path $Scratch 'stale\Classic\ClassicPluginsCS13\Entities.Generated.cs'
$text = [System.IO.File]::ReadAllText($stalePath)
$stale = $text.Replace('class Attachment :', 'class StaleAttachment :')
if ($text -eq $stale) { throw 'Stale fixture did not match the expected declaration.' }
[System.IO.File]::WriteAllText($stalePath, $stale, [System.Text.UTF8Encoding]::new($false))

foreach ($case in @(
    @('baseline', 'classic', 'Classic\ClassicPluginsCS13\ClassicPluginsCS13.csproj'),
    @('baseline', 'sdk', 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj'),
    @('missing', 'classic', 'Classic\ClassicPluginsCS13\ClassicPluginsCS13.csproj'),
    @('missing', 'sdk', 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj'),
    @('stale', 'classic', 'Classic\ClassicPluginsCS13\ClassicPluginsCS13.csproj'),
    @('directory', 'sdk', 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj'),
    @('override', 'sdk', 'SdkStyle\SdkPluginsCS10\SdkPluginsCS10.csproj')
)) {
    $count = if ($case[0] -eq 'baseline') { $Samples } else { 1 }
    foreach ($index in 1..$count) {
        $resultPath = Join-Path $Scratch "$($case[0])-$($case[1])-$index.json"
        $inputPath = Join-Path (Join-Path $Scratch $case[0]) $case[2]
        & dotnet (Join-Path $probe 'CodeGen.G1.dll') $sdk $inputPath | Set-Content -LiteralPath $resultPath -Encoding utf8
        if ($LASTEXITCODE -ne 0) { throw "Probe failed: $inputPath" }
        $r = Get-Content -LiteralPath $resultPath -Raw | ConvertFrom-Json
        if ($r.workspaceDiagnostics.Count -ne 0) { throw "Workspace diagnostics in $resultPath" }
        if (!$r.attributeTypes.PluginAttribute -or !$r.attributeTypes.EntityAttribute -or !$r.dependencyScope) {
            throw "Actual attribute generator did not produce expected types in $resultPath"
        }
        if ($case[0] -eq 'baseline' -and $r.errorCount -ne 0) { throw "Baseline compilation errors in $resultPath" }
        if ($case[1] -eq 'classic' -and $case[0] -eq 'baseline' -and !$r.analysis[0].facts.generatedAttachmentResolved) {
            throw 'Baseline generated Attachment was not resolved.'
        }
        if ($case[1] -eq 'classic' -and $case[0] -ne 'baseline' -and $r.analysis[0].facts.generatedAttachmentResolved) {
            throw 'Missing/stale fixture did not remove the generated Attachment declaration.'
        }
        if ($case[1] -eq 'classic') {
            $facts = $r.analysis[0].facts
            $contact = @($facts.plugins | Where-Object { $_.name -eq 'XrmGenTest.ContactGreetingPlugin' })
            if ($contact.Count -ne 1 -or @($contact[0].attributes | Where-Object { $_ -eq 'StepAttribute' }).Count -ne 2 -or
                $contact[0].attributes -notcontains 'ImageAttribute' -or
                $contact[0].dependencies -notcontains 'ContactOrchestrator:XrmGenTest.IContactOrchestrator' -or
                $facts.crossDocumentConstructorParameters -notcontains 'XrmGenTest.IContactPersister' -or
                $facts.assemblyAttributes.name -notcontains 'CodeGenGlobalOptionSetAttribute') {
                throw "Classic cross-document facts differ from the fixture in $resultPath"
            }
        }
        if ($case[1] -eq 'sdk') {
            $plugin = @($r.analysis[0].facts.plugins | Where-Object { $_.name -eq 'SdkPluginsCS10.Plugin1' })
            if ($plugin.Count -ne 1 -or $plugin[0].attributes -notcontains 'StepAttribute') {
                throw "SDK plugin facts differ from the fixture in $resultPath"
            }
        }
        if ($case[0] -eq 'directory' -and (!$r.conditionalType -or $r.nullable -ne 'Enable' -or $r.pluginAttributeAccessibility -ne 'Public')) {
            throw "Directory.Build.props settings did not reach the compilation and generator in $resultPath"
        }
        if ($case[0] -eq 'override' -and (!$r.conditionalType -or $r.nullable -ne 'Disable' -or $r.pluginAttributeAccessibility -ne 'Internal')) {
            throw "Project override did not reach the compilation and generator in $resultPath"
        }
        "$($case[0]) $($case[1]) #$index open=$($r.open.ms)ms compilation=$($r.compilation.ms)ms first-analysis=$($r.analysis[0].timing.ms)ms changed-analysis=$($r.changedAnalysis.ms)ms errors=$($r.errorCount)"
    }
}
Write-Output "Results: $Scratch"

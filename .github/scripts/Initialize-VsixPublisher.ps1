$ErrorActionPreference = 'Stop'

$installation = & vswhere -products * -requires Microsoft.Component.MSBuild -property installationPath -latest -version '[17.0,18.0)'
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($installation)) {
    throw 'Visual Studio 2022 was not found.'
}

$publisher = Join-Path $installation 'VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe'
$configPath = "$publisher.config"
if (-not (Test-Path -LiteralPath $publisher) -or -not (Test-Path -LiteralPath $configPath)) {
    throw "Publisher executable or configuration is missing: $publisher"
}

# The installed publisher can upload successfully and then crash in telemetry.
# Bind to the assemblies shipped beside it, rather than guessing NuGet versions.
[xml]$config = Get-Content -LiteralPath $configPath -Raw
$runtime = $config.SelectSingleNode('/configuration/runtime')
if ($null -eq $runtime) {
    $runtime = $config.CreateElement('runtime')
    $null = $config.DocumentElement.AppendChild($runtime)
}

$namespace = 'urn:schemas-microsoft-com:asm.v1'
$namespaces = [System.Xml.XmlNamespaceManager]::new($config.NameTable)
$namespaces.AddNamespace('asm', $namespace)
$binding = $runtime.SelectSingleNode('asm:assemblyBinding', $namespaces)
if ($null -eq $binding) {
    $binding = $config.CreateElement('assemblyBinding', $namespace)
    $null = $runtime.AppendChild($binding)
}

foreach ($name in @('System.Memory', 'System.Runtime.CompilerServices.Unsafe')) {
    $dll = Join-Path (Split-Path $publisher) "$name.dll"
    $identity = [Reflection.AssemblyName]::GetAssemblyName($dll)
    $version = $identity.Version.ToString()
    $token = ($identity.GetPublicKeyToken() | ForEach-Object { $_.ToString('x2') }) -join ''
    if ($identity.Name -ne $name -or [string]::IsNullOrWhiteSpace($token)) {
        throw "Unexpected assembly identity: $dll"
    }

    $dependency = $binding.SelectSingleNode("asm:dependentAssembly[asm:assemblyIdentity/@name='$name']", $namespaces)
    if ($null -eq $dependency) {
        $dependency = $config.CreateElement('dependentAssembly', $namespace)
        $assemblyIdentity = $config.CreateElement('assemblyIdentity', $namespace)
        $assemblyIdentity.SetAttribute('name', $name)
        $assemblyIdentity.SetAttribute('publicKeyToken', $token)
        $assemblyIdentity.SetAttribute('culture', 'neutral')
        $null = $dependency.AppendChild($assemblyIdentity)
        $null = $binding.AppendChild($dependency)
    }
    $redirect = $dependency.SelectSingleNode('asm:bindingRedirect', $namespaces)
    if ($null -eq $redirect) {
        $redirect = $config.CreateElement('bindingRedirect', $namespace)
        $null = $dependency.AppendChild($redirect)
    }
    $redirect.SetAttribute('oldVersion', '0.0.0.0-65535.65535.65535.65535')
    $redirect.SetAttribute('newVersion', $version)
    Write-Host "Binding $name to installed assembly version $version."
}

$config.Save($configPath)

# This exercises telemetry at shutdown without credentials or a Marketplace upload.
& $publisher version
if ($LASTEXITCODE -ne 0) {
    throw "Publisher preflight failed with exit code $LASTEXITCODE."
}

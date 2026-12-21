param(
    [Parameter(Mandatory = $true)][string] $CommandsFile,
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [Parameter(Mandatory = $true)][string] $EvidenceFile,
    [switch] $Hosted
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$CommandsFile = (Resolve-Path -LiteralPath $CommandsFile).ProviderPath
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
$EvidenceFile = [IO.Path]::GetFullPath($EvidenceFile)
if (!$Hosted) {
    & (Join-Path $PSScriptRoot 'Invoke-DesktopEvidence.ps1') -WorkerScript $PSCommandPath `
        -CommandsFile $CommandsFile -OutputDirectory $OutputDirectory -EvidenceFile $EvidenceFile
    exit $LASTEXITCODE
}
if ($PSVersionTable.PSEdition -ne 'Desktop') { throw 'The SDK evidence worker requires the desktop CLR.' }
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Producer capture requires a new scratch directory.' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -AssemblyName WindowsBase
$spec = Get-Content -LiteralPath $CommandsFile -Raw | ConvertFrom-Json
$commands = @($spec.commands | Where-Object Kind -EQ Vssdk)
if (!$commands.Count) { throw 'No SDK package commands were captured.' }
$tools = @($commands | ForEach-Object { Split-Path -Parent $_.Tool } | Select-Object -Unique)
if ($tools.Count -ne 1) { throw 'The capture requires one qualified SDK tool location.' }
$toolsDirectory = $tools[0]
$fingerprint = (Get-FileHash -LiteralPath (Join-Path $toolsDirectory 'VsixUtil.exe') -Algorithm SHA256).Hash
if ($fingerprint -cne 'E0816228856CEDFC028B86F5B88BC0B65F7A7AB4A5076BF28A36E7982096C924') {
    throw 'Unqualified SDK producer binary.'
}
$resolve = [ResolveEventHandler] {
    param($sender, $event)
    $name = ([Reflection.AssemblyName]::new($event.Name)).Name + '.dll'
    foreach ($directory in @($toolsDirectory, (Join-Path $toolsDirectory 'lib'))) {
        $path = Join-Path $directory $name
        if (Test-Path -LiteralPath $path) { return [Reflection.Assembly]::LoadFrom($path) }
    }
    return $null
}
[AppDomain]::CurrentDomain.add_AssemblyResolve($resolve)
$commandLine = [Reflection.Assembly]::LoadFrom((Join-Path $toolsDirectory 'VsixCommandLine.dll'))
$sdk = [Reflection.Assembly]::LoadFrom((Join-Path $toolsDirectory 'VsixUtil.exe'))
Add-Type -ReferencedAssemblies @((Join-Path $toolsDirectory 'VsixCommandLine.dll'),
    [Uri].Assembly.Location, [IO.Packaging.Package].Assembly.Location) `
    -TypeDefinition ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Onboarding\VssdkCaptureFileSystem.cs.txt')))
$flags = [Reflection.BindingFlags]'Public,NonPublic,Instance'
$static = [Reflection.BindingFlags]'Public,NonPublic,Static'
$utilities = $sdk.GetType('Microsoft.VisualStudio.Sdk.VsixUtil.Utilities', $true)

function Read-Archive([string] $Path) {
    $archive = [IO.Compression.ZipFile]::OpenRead($Path)
    $entries = @()
    $texts = @{}
    try {
        foreach ($entry in $archive.Entries) {
            $stream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-', '') }
            finally { $sha.Dispose(); $stream.Dispose() }
            $entries += @{ Name = $entry.FullName; Length = $entry.Length; Hash = $hash }
            if ($entry.FullName -in @('manifest.json', 'catalog.json', 'extension.vsixmanifest')) {
                $reader = [IO.StreamReader]::new($entry.Open())
                try { $texts[$entry.FullName] = $reader.ReadToEnd() } finally { $reader.Dispose() }
            }
        }
    } finally { $archive.Dispose() }
    return @{
        Facts = @{ Length = (Get-Item -LiteralPath $Path).Length
            Sha256 = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash; Entries = $entries }
        Texts = $texts
    }
}
function Read-Experimental([string] $Xml) {
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create([IO.StringReader]::new($Xml), $settings)
    $document = [Xml.XmlDocument]::new()
    try { $document.Load($reader) } finally { $reader.Dispose() }
    $names = [Xml.XmlNamespaceManager]::new($document.NameTable)
    $names.AddNamespace('v', 'http://schemas.microsoft.com/developer/vsx-schema/2011')
    $installation = $document.SelectSingleNode('/v:PackageManifest/v:Installation', $names)
    if (!$installation) { throw 'Missing SDK installation declaration.' }
    $value = $installation.GetAttribute('Experimental')
    if ($value -notin @('', 'true', 'false')) { throw 'Unsupported experimental package value.' }
    return $value -eq 'true'
}

$records = @()
$seen = @{}
foreach ($command in $commands) {
    $directory = Join-Path $OutputDirectory ([string]$records.Count)
    [void][IO.Directory]::CreateDirectory($directory)
    $inner = [Activator]::CreateInstance($commandLine.GetType('Microsoft.VisualStudio.Sdk.FileSystem', $true), $true)
    $logger = [Activator]::CreateInstance($commandLine.GetType('Microsoft.VisualStudio.Sdk.Logger', $true),
        $flags, $null, [object[]]@([Console]::OpenStandardError(), [Console]::OpenStandardOutput()), $null)
    $originalCommand = [Activator]::CreateInstance($sdk.GetType('Microsoft.VisualStudio.Sdk.VsixUtil.PackageCommand', $true),
        $flags, $null, [object[]]@($inner, $logger), $null)
    $parser = [Activator]::CreateInstance($commandLine.GetType('Microsoft.VisualStudio.Sdk.CommandLineParser', $true),
        [object[]]@('CapturedVsixProducer', $logger))
    $parser.AddCommand('package', $originalCommand)
    $selectedCommand = $null
    $selected = $parser.Parse([string[]]$command.Arguments, [ref]$selectedCommand)
    foreach ($unsupported in @('update', 'resourcePackagesManifest', 'componentManifest', 'legacy')) {
        if ($selected.ContainsKey($unsupported)) { throw "Unsupported actual SDK mode: $unsupported" }
    }
    [string]$originalPath = [IO.Path]::GetFullPath($selected['outputPath'])
    if ($seen.ContainsKey($originalPath)) { throw "Repeated SDK package output: $originalPath" }
    $seen[$originalPath] = $true
    $root = [IO.Path]::GetFullPath($spec.artifactRoot).TrimEnd('\') + '\'
    if (!$originalPath.StartsWith($root, [StringComparison]::OrdinalIgnoreCase)) {
        throw "SDK output is outside the captured artifact root: $originalPath"
    }
    $original = Read-Archive $originalPath
    [string]$archive = Join-Path $directory ([IO.Path]::GetFileName($originalPath))
    $snapshot = Join-Path $directory 'pre-metadata.vsix'
    $fs = [VssdkCaptureFileSystem]::new($inner, $archive, $snapshot)
    $replayCommand = [Activator]::CreateInstance($sdk.GetType('Microsoft.VisualStudio.Sdk.VsixUtil.PackageCommand', $true),
        $flags, $null, [object[]]@($fs, $logger), $null)
    $selected['outputPath'] = $archive
    if (!$selected.ContainsKey('vsixSchemaPath')) {
        [string]$schemas = Join-Path (Split-Path -Parent $toolsDirectory) 'schemas'
        if (!(Test-Path -LiteralPath (Join-Path $schemas 'PackageManifestSchema.xsd'))) {
            throw 'The qualified producer package schemas are missing.'
        }
        $selected['vsixSchemaPath'] = $schemas
    }
    if ($replayCommand.Validate($selected) -ne 0) { throw 'SDK replay command validation failed.' }
    $code = $replayCommand.Execute($selected)
    if ($code -ne 0) {
        $logger.Dispose()
        throw "SDK evidence replay failed for $originalPath with $code."
    }
    $pre = Read-Archive $snapshot
    $originalFiles = @{}
    foreach ($entry in $original.Facts.Entries) {
        if ($originalFiles.ContainsKey($entry.Name)) { throw 'Duplicate original archive entry.' }
        $originalFiles[$entry.Name] = $entry
    }
    [long]$baseSize = 0
    $preFiles = @{}
    foreach ($entry in $pre.Facts.Entries) {
        if ($entry.Name -eq '[Content_Types].xml' -or $entry.Name.StartsWith('_rels/')) { continue }
        if (!$originalFiles.ContainsKey($entry.Name) -or $originalFiles[$entry.Name].Hash -cne $entry.Hash) {
            throw "SDK replay did not bind original payload bytes: $originalPath!$($entry.Name)"
        }
        $baseSize += $entry.Length
        if ($preFiles.ContainsKey($entry.Name)) { throw 'Duplicate replayed payload entry.' }
        $preFiles[$entry.Name] = $true
    }
    foreach ($entry in $original.Facts.Entries) {
        if ($entry.Name -in @('[Content_Types].xml', 'manifest.json', 'catalog.json') -or
            $entry.Name.StartsWith('_rels/') -or $entry.Name.Contains('/_rels/')) { continue }
        if (!$preFiles.ContainsKey($entry.Name)) {
            throw "SDK replay omitted an original payload: $originalPath!$($entry.Name)"
        }
    }
    $manifestText = [string]$original.Texts['manifest.json']
    $catalogText = [string]$original.Texts['catalog.json']
    $catalog = $catalogText | ConvertFrom-Json
    $packages = @($catalog.packages | Where-Object type -EQ Vsix)
    if ($packages.Count -ne 1) { throw 'SDK catalog must identify one package.' }
    $package = $packages[0]
    $identity = @{ Id = $package.id; Version = $package.version
        IsExperimental = (Read-Experimental $original.Texts['extension.vsixmanifest']) }
    foreach ($field in @{ productArch = 'ProductArchitecture'; language = 'Language' }.GetEnumerator()) {
        $property = $package.PSObject.Properties[$field.Key]
        if ($property) { $identity[$field.Value] = $property.Value }
    }
    $catalogModel = $utilities.GetMethod('JsonToCatalog', $static).Invoke($null, [object[]]@($catalogText))
    $model = @($catalogModel.Packages | Where-Object { $_.GetType().Name -eq 'VsixPackage' })[0]
    $model.InstallSizes.GetType().GetProperty('TargetDrive').SetValue($model.InstallSizes, $baseSize)
    $model.Payloads[0].Size = $pre.Facts.Length + 4096
    [string]$catalogDraft = $utilities.GetMethod('CatalogToJson', $static).Invoke($null, [object[]]@($catalogModel))
    $arguments = [object[]]@($manifestText, $null)
    if (!$utilities.GetMethod('TryCreateVsixPackageFromManifest', $static).Invoke($null, $arguments)) {
        throw 'The SDK rejected its captured output manifest.'
    }
    $manifestModel = $arguments[1]
    $manifestModel.InstallSizes.GetType().GetProperty('TargetDrive').SetValue(
        $manifestModel.InstallSizes, [long]($baseSize + $catalogDraft.Length))
    [string]$manifestDraft = $utilities.GetMethod('VsixPackageToJson', $static).Invoke($null, [object[]]@($manifestModel))
    $sourceModel = [Activator]::CreateInstance($utilities.GetMethod('CopyExtensionManifest', $static).GetParameters()[3].ParameterType)
    $fileProcessor = [Activator]::CreateInstance($sdk.GetType('Microsoft.VisualStudio.Sdk.VsixUtil.FileItemProcessor', $true), $true)
    $memory = [IO.MemoryStream]::new()
    try {
        $arguments = [object[]]@([IO.File]::ReadAllText($selected['sourceManifest']), $memory,
            '/extension.vsixmanifest', $sourceModel, $fileProcessor, $null, $null, $null)
        [void]$utilities.GetMethod('CopyExtensionManifest', $static).Invoke($null, $arguments)
    } finally { $memory.Dispose() }
    $installationRoot = 'Extensions'
    if ($selected.ContainsKey('installationRoot')) { $installationRoot = $selected['installationRoot'].ToString() }
    $folder = $null
    if ($selected.ContainsKey('installationFolder')) { $folder = [string]$selected['installationFolder'] }
    if ((Get-FileHash -LiteralPath $originalPath -Algorithm SHA256).Hash -cne $original.Facts.Sha256) {
        throw "Evidence replay modified an original output: $originalPath"
    }
    $records += @{
        RelativePath = $originalPath.Substring($root.Length); SourceHash = $original.Facts.Sha256
        ToolHash = $fingerprint
        Sdk = @{ Producer = 'Microsoft.VSSDK.BuildTools/18.15.90'; Package = $identity
            PreMetadataArchive = $pre.Facts; ProvisionalCatalogJson = $catalogDraft; ProvisionalManifestJson = $manifestDraft
            IsUpdate = $false; HasResourcePackages = $false; HasExternalComponentManifest = $false }
        Directory = @{ Producer = 'Microsoft.VSSDK.BuildTools/18.15.90'; Package = $identity
            InstallationRoot = $installationRoot; InputsCaptured = $true; InstallationFolder = $folder
            ExistingExtensionDirectory = $sourceModel.ExtensionDir }
    }
    Write-Host "SDK_PRODUCER_CAPTURE $($records[-1].RelativePath)"
}
@{ ArtifactRoot = $spec.artifactRoot; Sdk = $records } | ConvertTo-Json -Depth 40 |
    Set-Content -LiteralPath $EvidenceFile -Encoding UTF8

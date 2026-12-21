[CmdletBinding()]
param(
  [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9_.-]*$')]
  [string] $Configuration = 'Release',
  [Parameter(Mandatory = $true)]
  [string] $OfficialBuildId,
  [Parameter(Mandatory = $true)]
  [string] $VisualStudioDropName,
  [ValidateSet('Reference', 'PreSign', 'PostSign')]
  [string] $Stage = 'PostSign',
  [switch] $CI
)

$ErrorActionPreference = 'Stop'
$prepareMachine = $false
$restore = $false
$binaryLog = $true
. (Join-Path $PSScriptRoot 'common\tools.ps1')
$afterSigning = Join-Path (Split-Path (InitializeToolset)) 'AfterSigning.proj'
$setup = Join-Path $RepoRoot "artifacts\VSSetup\$Configuration\Insertion"
$stubRoot = Join-Path $RepoRoot "artifacts\VSSetup.obj\$Configuration"
$evidence = Join-Path $RepoRoot "artifacts\log\$Configuration\VersionStamp"
if ($Stage -ne 'Reference') {
  $hostDll = Join-Path $RepoRoot 'artifacts\tmp\versionstamp\host\VersionStamp.Host.dll'
  $dotnet = Join-Path $RepoRoot '.dotnet\dotnet.exe'
  & $dotnet $hostDll refresh-exact-sizes $setup `
    (Join-Path $evidence 'VSSetup.marker-inventory.json.producers.json') `
    (Join-Path $evidence "installer-exact-sizes-$Stage.json")
  if ($LASTEXITCODE) { throw "Exact payload-size finalization failed for $Stage." }
}
$stubs = @(Get-ChildItem -LiteralPath $stubRoot -Filter '*.stub' -File -Recurse)
if ($stubs.Count -eq 0) {
  throw "No insertion-component stubs were found in $stubRoot."
}
$outputs = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
$payloads = @{}
foreach ($stub in $stubs) {
  $parts = ([IO.File]::ReadAllText($stub.FullName).Trim()).Split('/')
  if ($parts.Count -ne 3 -or $parts[0] -ne $stub.BaseName -or !$parts[2]) {
    throw "Invalid insertion-component stub: $($stub.FullName)"
  }
  foreach ($name in $parts[0..1]) {
    if (!$name -or $name.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or $name -in '.', '..') {
      throw "Invalid insertion artifact name in $($stub.FullName)."
    }
  }
  $source = Join-Path $setup "$($parts[0]).json"
  $payload = Join-Path $setup $parts[1]
  if (!(Test-Path -LiteralPath $source -PathType Leaf) -or !(Test-Path -LiteralPath $payload -PathType Leaf)) {
    throw "Missing insertion manifest or payload for $($stub.FullName)."
  }
  $payloads[$payload] = (Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash
  $resolved = [IO.Path]::ChangeExtension($source, '.vsmand')
  [void]$outputs.Add($resolved)
  $component = [IO.Path]::GetRelativePath($stubRoot, $stub.DirectoryName)
  [void]$outputs.Add((Join-Path $setup "$component.vsman"))
}

# SDK payload-info inputs omit the VSIX bytes whose hashes change during stamping and signing.
foreach ($output in $outputs) {
  if ([IO.Path]::GetExtension($output) -eq '.vsmand' -and [IO.File]::Exists($output)) {
    [IO.File]::Delete($output)
  }
}
MSBuild $afterSigning /t:GenerateVisualStudioInsertionManifests `
  "/p:RepoRoot=$RepoRoot" "/p:Configuration=$Configuration" /p:OfficialBuild=true `
  "/p:OfficialBuildId=$OfficialBuildId" "/p:VisualStudioDropName=$VisualStudioDropName" `
  /p:GenerateSbom=false /p:EnableNgenOptimization=false `
  "/bl:$evidence\installer-metadata-$Stage.binlog"
foreach ($output in $outputs) {
  if (!(Test-Path -LiteralPath $output -PathType Leaf)) {
    throw "Insertion metadata was not generated: $output"
  }
}
foreach ($payload in $payloads.Keys) {
  if ((Get-FileHash -LiteralPath $payload -Algorithm SHA256).Hash -ne $payloads[$payload]) {
    throw "Insertion metadata generation changed a finalized payload: $payload"
  }
}
@($outputs | Sort-Object | ForEach-Object { [IO.Path]::GetRelativePath($setup, $_) }) |
  ConvertTo-Json -AsArray | Set-Content -LiteralPath (Join-Path $evidence 'installer-manifests.json')
if ($Stage -ne 'Reference') {
  $exact = Get-Content -LiteralPath (Join-Path $evidence "installer-exact-sizes-$Stage.json") -Raw | ConvertFrom-Json
  $exact.lengths | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $evidence 'installer-manifests.json.exact.json')
}

[CmdletBinding()]
param(
  [Parameter(Mandatory)][string] $OfficialRoot,
  [Parameter(Mandatory)][string] $ArtifactsRoot,
  [Parameter(Mandatory)][string] $WorkRoot,
  [Parameter(Mandatory)][string] $OutputDirectory,
  [Parameter(Mandatory)][string] $Configuration,
  [Parameter(Mandatory)][string] $DotNet,
  [Parameter(Mandatory)][string] $HostDll
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
[void][IO.Directory]::CreateDirectory($OutputDirectory)
[void][IO.Directory]::CreateDirectory($WorkRoot)
$valuesPath = Join-Path $WorkRoot 'empty-values.json'
Set-Content -LiteralPath $valuesPath -Value '{}' -Encoding utf8

function Get-Binaries([string] $InventoryPath) {
  $result = [Collections.Generic.Dictionary[string, object]]::new([StringComparer]::Ordinal)
  $items = Get-Content -LiteralPath $InventoryPath -Raw | ConvertFrom-Json
  foreach ($item in $items) {
    if ([IO.Path]::GetExtension($item.Parts[-1]).ToLowerInvariant() -notin @('.dll', '.exe', '.pdb')) {
      continue
    }
    $key = ConvertTo-Json -InputObject @($item.Parts) -Compress
    $result.Add($key, $item)
  }
  return ,$result
}

$results = foreach ($name in @('PackageArtifacts', 'VSSetup')) {
  $result = [ordered]@{
    artifact = $name
    status = 'unavailable'
    reason = $null
    officialBinaries = 0
    shadowBinaries = 0
    identical = 0
    different = 0
    officialOnly = 0
    shadowOnly = 0
    examples = [ordered]@{ different = @(); officialOnly = @(); shadowOnly = @() }
  }
  try {
    $official = Join-Path $OfficialRoot $name
    $shadow = if ($name -eq 'PackageArtifacts') {
      Join-Path $ArtifactsRoot "packages\$Configuration"
    } else {
      Join-Path $ArtifactsRoot "VSSetup\$Configuration"
    }
    foreach ($path in @($official, $shadow)) {
      if (!(Test-Path -LiteralPath $path -PathType Container)) {
        throw "Artifact directory is missing: $path"
      }
    }
    foreach ($side in @('official', 'shadow')) {
      $root = if ($side -eq 'official') { $official } else { $shadow }
      $inventory = Join-Path $WorkRoot "$name.$side.json"
      $log = Join-Path $OutputDirectory "$name.$side.inventory.log"
      & $DotNet $HostDll inventory $root $valuesPath $inventory *> $log
      if ($LASTEXITCODE -ne 0) {
        throw "Inventory of $side $name failed with exit code $LASTEXITCODE; see $log."
      }
    }
    $reference = Get-Binaries (Join-Path $WorkRoot "$name.official.json")
    $actual = Get-Binaries (Join-Path $WorkRoot "$name.shadow.json")
    if ($reference.Count -eq 0 -or $actual.Count -eq 0) {
      throw "No binary leaves found for $name on one or both sides."
    }
    $result.officialBinaries = $reference.Count
    $result.shadowBinaries = $actual.Count
    foreach ($key in $reference.Keys) {
      if (!$actual.ContainsKey($key)) {
        $result.officialOnly++
        if ($result.examples.officialOnly.Count -lt 100) { $result.examples.officialOnly += $key }
      } elseif ($reference[$key].Hash -cne $actual[$key].Hash) {
        $result.different++
        if ($result.examples.different.Count -lt 100) { $result.examples.different += $key }
      } else {
        $result.identical++
      }
    }
    foreach ($key in $actual.Keys) {
      if (!$reference.ContainsKey($key)) {
        $result.shadowOnly++
        if ($result.examples.shadowOnly.Count -lt 100) { $result.examples.shadowOnly += $key }
      }
    }
    $result.status = 'inconclusive'
    $result.reason = 'Raw binary hashes include signing and optimization differences; this is not an equivalence verdict.'
  } catch {
    $result.reason = $_.Exception.Message
    Write-Host "##vso[task.logissue type=warning]Official $name comparison unavailable: $($result.reason)"
  }
  [pscustomobject]$result
}

[ordered]@{
  status = 'report-only'
  description = 'Byte comparisons of DLL, EXE, and PDB leaves, including those inside ZIP, NuGet, and VSIX archives. Paths and contents are not normalized.'
  artifacts = @($results)
} | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'official-comparison.json') -Encoding utf8
# Inventory failures are reported above and must not fail the report-only task.
$global:LASTEXITCODE = 0

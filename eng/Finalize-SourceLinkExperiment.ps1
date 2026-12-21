[CmdletBinding()]
param(
  [Parameter(Mandatory)][string] $ClosureRoot,
  [Parameter(Mandatory)][string] $WorkRoot,
  [Parameter(Mandatory)][string] $ObjectRoot,
  [Parameter(Mandatory)][string] $ToolPath,
  [Parameter(Mandatory)][string] $InspectorPath,
  [Parameter(Mandatory)][string] $ProofPath,
  [Parameter(Mandatory)][string] $DotNetPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
function Invoke-Checked([string[]] $Arguments) {
  & $DotNetPath @Arguments
  if ($LASTEXITCODE -ne 0) { throw "SourceLink validation failed: $Arguments" }
}
if (Test-Path -LiteralPath $WorkRoot) { throw "The SourceLink proof directory already exists: $WorkRoot" }
[void][IO.Directory]::CreateDirectory($WorkRoot)
$values = @{}
$editsByKey = @{}
foreach ($capture in Get-ChildItem -LiteralPath $ObjectRoot -Filter *.sourcelink.revisions.json -Recurse -File) {
  $fresh = Get-Content -LiteralPath $capture.FullName -Raw | ConvertFrom-Json -AsHashtable
  foreach ($key in $fresh.Keys) {
    if ($key -cnotmatch '^SourceLinkRevision_([0-9a-f]{40}|[0-9a-f]{64})$') {
      throw "Invalid SourceLink replacement key: $key"
    }
    $marker = $Matches[1]
    if ($values.ContainsKey($key) -and $values[$key] -cne $fresh[$key]) {
      throw "Conflicting SourceLink revisions: $key"
    }
    $values[$key] = $fresh[$key]
    $editsByKey[$key] = @{ handler = 'sourceLink'; markerText = $marker; valueKey = $key }
  }
}
if (!$values.Count) { throw 'No SourceLink producer replacements were captured.' }
$allValues = Join-Path $WorkRoot 'all-source-values.json'
$values | ConvertTo-Json | Set-Content -LiteralPath $allValues -Encoding utf8
$before = Join-Path $WorkRoot 'expanded-neutral'
$after = Join-Path $WorkRoot 'expanded-finalized'
$beforeInventory = Join-Path $WorkRoot 'neutral-inventory.json'
$afterInventory = Join-Path $WorkRoot 'finalized-inventory.json'
Invoke-Checked @($ProofPath, 'expand-packages', $ClosureRoot, $before, (Join-Path $WorkRoot 'neutral-expansion.json'))
Invoke-Checked @($InspectorPath, 'inventory', $before, $allValues, $beforeInventory)
$inventory = @(Get-Content -LiteralPath $beforeInventory -Raw | ConvertFrom-Json -AsHashtable)
$expansion = Get-Content -LiteralPath (Join-Path $WorkRoot 'neutral-expansion.json') -Raw | ConvertFrom-Json -AsHashtable
$artifacts = @{}
foreach ($artifact in $inventory) { $artifacts[$artifact.Parts[0]] = $artifact }
$groups = @{}
$namePolicies = @{}
$pathPolicies = @{}
$matchSignatures = @{}
$selected = @()
foreach ($leaf in $expansion.leaves) {
  $edits = @($editsByKey.Values | Where-Object {
    $leaf.sourceLink -and $leaf.sourceLink.Contains($_.markerText, [StringComparison]::Ordinal)
  })
  if ($edits.Count) { $selected += $leaf }
  $signature = ConvertTo-Json -InputObject @($edits | Sort-Object valueKey) -Depth 8 -Compress
  $name = [IO.Path]::GetFileName($leaf.path)
  # The stamper selects embedded symbols by their PE's name with a .pdb extension.
  if ($leaf.embedded) { $name = [IO.Path]::ChangeExtension($name, '.pdb') }
  if (!$namePolicies.ContainsKey($name)) { $namePolicies[$name] = @{} }
  $namePolicies[$name][$signature] = $true
  $immediate = $leaf.parts[-1].Replace('\', '/')
  $match = $(if ($leaf.embedded) { $name } elseif ($leaf.parts.Count -eq 1) { '**/' + $immediate } else { $immediate })
  if ($matchSignatures.ContainsKey($match) -and $matchSignatures[$match] -cne $signature) {
    throw "Immediate-container path has conflicting SourceLink policies: $match"
  }
  $matchSignatures[$match] = $signature
  $artifact = $artifacts[$leaf.path]
  $pathPolicies[$leaf.path] = @{
    name = $name; signature = $signature; match = $match
    managed = [bool](!$leaf.embedded -and $artifact.Facts -and $artifact.Facts.Identity)
  }
  if ($edits.Count -and !$groups.ContainsKey($signature)) {
    $groups[$signature] = @{ name = "SourceLink$($groups.Count)"; edits = $edits }
  }
}
if (!$selected.Count) { throw 'No compiled symbols contain the captured SourceLink placeholders.' }
$preserve = @{}
foreach ($entry in $namePolicies.GetEnumerator() | Where-Object { $_.Value.Count -gt 1 -and $_.Value.ContainsKey('[]') }) {
  foreach ($policy in $pathPolicies.Values | Where-Object { $_.name -eq $entry.Key -and $_.signature -eq '[]' }) {
    $preserve[$policy.match] = $true
  }
}
$active = @{}
foreach ($policy in $pathPolicies.Values | Where-Object { !$preserve.ContainsKey($_.match) }) {
  if (!$active.ContainsKey($policy.name)) { $active[$policy.name] = @{} }
  if (!$active[$policy.name].ContainsKey($policy.signature)) { $active[$policy.name][$policy.signature] = @() }
  $active[$policy.name][$policy.signature] += $policy.managed
}
$buckets = @{}
foreach ($name in $active.Keys) {
  $policies = $active[$name]
  foreach ($signature in $policies.Keys | Where-Object { $_ -cne '[]' }) {
    $operation = $groups[$signature].name
    $bucket = $operation
    $rule = @{ operation = $operation; fileNames = @() }
    if ($policies.Count -gt 1) {
      $types = @($policies[$signature] | Sort-Object -Unique)
      $others = @($policies.Keys | Where-Object { $_ -cne $signature } | ForEach-Object { $policies[$_] })
      if ($types.Count -ne 1 -or $types[0] -in $others) { throw "Unresolved SourceLink filename policy: $name" }
      $rule.isManagedPE = $types[0]
      $bucket += "|$($types[0])"
    }
    if (!$buckets.ContainsKey($bucket)) { $buckets[$bucket] = $rule }
    $buckets[$bucket].fileNames += $name
  }
}
$rulesets = @()
if ($preserve.Count) {
  $rulesets += @{ name = 'PreservePrebuilt'; patterns = @($preserve.Keys | Sort-Object); rules = @() }
}
$rulesets += @{ name = 'Default'; rules = @($buckets.Values) }
$operations = @($groups.Values | ForEach-Object { @{ name = $_.name; edits = @($_.edits) } })
$selectedValues = @{}
foreach ($key in @($operations.edits.valueKey | Sort-Object -Unique)) { $selectedValues[$key] = $values[$key] }
$config = Join-Path $WorkRoot 'source-config.json'
$valueFile = Join-Path $WorkRoot 'source-values.json'
@{ operations = $operations; rulesets = $rulesets } | ConvertTo-Json -Depth 12 |
  Set-Content -LiteralPath $config -Encoding utf8
$selectedValues | ConvertTo-Json | Set-Content -LiteralPath $valueFile -Encoding utf8
$externalIds = @{}
foreach ($leaf in $selected | Where-Object { !$_.embedded }) { $externalIds[$leaf.symbolId] = $true }
$pairs = @($expansion.leaves | Where-Object {
  $_.portablePe -and (($_.embedded -and $_ -in $selected) -or (!$_.embedded -and $externalIds.ContainsKey($_.symbolId)))
}).Count
$peIds = @{}
foreach ($leaf in $expansion.leaves | Where-Object { $_.portablePe -and !$_.embedded }) { $peIds[$leaf.symbolId] = $true }
$standalone = @($selected | Where-Object { !$_.embedded -and !$peIds.ContainsKey($_.symbolId) }).Count
$coverage = Join-Path $WorkRoot 'expected-coverage.json'
@{ expectedSymbolPairs = $pairs; expectedStandalonePdbs = $standalone; versionSurfaces = 0; selectedSymbolLeaves = $selected.Count } |
  ConvertTo-Json | Set-Content -LiteralPath $coverage -Encoding utf8
Invoke-Checked @($ToolPath, 'stamp', '--closure', $ClosureRoot, '--config', $config, '--values', $valueFile,
  '--work', (Join-Path $WorkRoot 'stamp-work'), '--report', (Join-Path $WorkRoot 'stamp-report.json'))
Invoke-Checked @($ProofPath, 'expand-packages', $ClosureRoot, $after, (Join-Path $WorkRoot 'finalized-expansion.json'))
Invoke-Checked @($InspectorPath, 'inventory', $after, $valueFile, $afterInventory)
Invoke-Checked @($ProofPath, $before, $after, $beforeInventory, $afterInventory, $valueFile,
  (Join-Path $WorkRoot 'proof.json'), '--packaged-source-only', $coverage)
Write-Host "SOURCELINK_FINALIZATION=PASS pairs=$pairs standalonePdbs=$standalone"

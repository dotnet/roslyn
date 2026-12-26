[CmdletBinding()]
param(
  [ValidateSet('Reference', 'Stamp', 'VerifySigned', 'VerifyInstallers', 'Compare', 'RawDiff', 'RecomputeIdentity', 'CaptureProducers', 'PrepareSigning', 'SnapshotSigned')]
  [string] $Mode = 'Stamp',
  [string] $Configuration = 'Release',
  [string] $BinRoot,
  [string] $WorkRoot,
  [string] $EvidenceRoot,
  [ValidateSet('Reference', 'Marker')]
  [string] $ProducerStage = 'Marker',
  [switch] $RequireReadyToRun,
  [switch] $FinalizeSourceLink,
  [switch] $PreserveCompilerOutputs,
  # RawDiff compares signed outputs with the signed ordinary snapshot.
  [switch] $Signed,
  # Stamper recomputes identity over the combined SourceLink closure before outputs are applied.
  [ValidateSet('Stamper', 'Host', 'None')]
  [string] $IdentityRecompute = 'None'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnet = Join-Path $repo '.dotnet\dotnet.exe'
$evidence = if ($EvidenceRoot) { [IO.Path]::GetFullPath($EvidenceRoot, $repo) } else { Join-Path $repo "artifacts\log\$Configuration\VersionStamp" }
$scratch = if ($WorkRoot) { [IO.Path]::GetFullPath($WorkRoot, $repo) } else { Join-Path $repo 'artifacts\tmp\versionstamp' }
$hostOutput = Join-Path $scratch 'host'
$hostDll = Join-Path $hostOutput 'VersionStamp.Host.dll'
if (!$BinRoot) {
  $BinRoot = Join-Path $repo 'artifacts\bin'
}
$components = [ordered]@{ bin = [IO.Path]::GetFullPath($BinRoot) }
foreach ($component in @('packages', 'VSSetup')) {
  $path = Join-Path $repo "artifacts\$component"
  if (Test-Path -LiteralPath $path -PathType Container) {
    $components[$component] = $path
  }
}
if ($Mode -in @('CaptureProducers', 'Reference', 'Stamp', 'Compare', 'RawDiff', 'RecomputeIdentity', 'SnapshotSigned')) {
  foreach ($component in @('bin', 'packages', 'VSSetup')) {
    if (!$components.Contains($component) -or !(Test-Path -LiteralPath $components[$component] -PathType Container)) {
      throw "Required $component build output is missing."
    }
  }
}
[void][IO.Directory]::CreateDirectory($evidence)
[void][IO.Directory]::CreateDirectory($scratch)

function Invoke-Logged([string] $Name, [string[]] $Arguments) {
  $log = Join-Path $evidence "$Name.log"
  & $dotnet @Arguments *> $log
  $code = $LASTEXITCODE
  Get-Content -LiteralPath $log -Tail 12 | Write-Host
  if ($code -ne 0) {
    throw "$Name failed with exit code $code. See $log"
  }
}

function Get-IdentityReplacements([hashtable] $Values) {
  # Mirrors the host's equal-length marker convention: each domain's file and informational
  # markers, its VS_FIXEDFILEINFO file version, and its numeric product-version placeholder.
  $domains = @('Roslyn', 'Razor', 'RoslynAuto', 'RazorVsix', 'EditorConfig')
  $text = @()
  $fixed = @()
  for ($index = 0; $index -lt $domains.Count; $index++) {
    $domain = $domains[$index]
    if (!$Values.ContainsKey("$($domain)FileVersion")) { continue }
    $fileMarker = $Values["$($domain)FileVersionMarker"]
    $informationalMarker = $Values["$($domain)InformationalVersionMarker"]
    if (!$fileMarker -or !$informationalMarker) {
      return @{ skipped = "$domain uses the default long markers; identity can only be recomputed for equal-length markers." }
    }
    foreach ($pair in @(@($fileMarker, $Values["$($domain)FileVersion"]), @($informationalMarker, $Values["$($domain)InformationalVersion"]))) {
      if ($pair[0].Length -ne $pair[1].Length) {
        return @{ skipped = "$domain marker '$($pair[0])' is not as long as '$($pair[1])'." }
      }
      $text += [ordered]@{ marker = $pair[0]; value = $pair[1] }
    }
    $component = 255 - $index
    $fixed += [ordered]@{ marker = $fileMarker; value = $Values["$($domain)FileVersion"] }
    $fixed += [ordered]@{ marker = "$component.$component.$component.0"; value = $Values["$($domain)ProductVersion"] }
  }
  if ($Values.ContainsKey('CompilerCommitHash')) {
    $text += [ordered]@{ marker = 'STAMP-COMMIT-wwwwwwwwwwwwwwwwwwwwwwwwwww'; value = $Values['CompilerCommitHash'] }
  }
  if (!$text.Count) { return @{ skipped = 'No version values were captured.' } }
  return @{ replacements = $text; fixedVersionReplacements = $fixed }
}

function Get-StrongNameKeyFiles {
  # Arcade signs Razor's AspNetCore and Open keyed assemblies with these full key pairs at compile
  # time; the marker build only public-signs them.
  $global = Get-Content -LiteralPath (Join-Path $repo 'global.json') -Raw | ConvertFrom-Json
  $version = $global.'msbuild-sdks'.'Microsoft.DotNet.Arcade.Sdk'
  $caches = @($env:NUGET_PACKAGES, (Join-Path $repo '.packages'), (Join-Path $env:USERPROFILE '.nuget\packages')) | Where-Object { $_ }
  foreach ($cache in $caches) {
    $snk = Join-Path $cache "microsoft.dotnet.arcade.sdk\$version\tools\snk"
    if (Test-Path -LiteralPath $snk -PathType Container) {
      return @('AspNetCore.snk', 'Open.snk' | ForEach-Object { Join-Path $snk $_ } | Where-Object { Test-Path -LiteralPath $_ })
    }
  }
  throw "Arcade SDK $version strong-name keys were not found in: $($caches -join ', ')"
}

function Copy-Closure([string] $Source, [string] $Destination) {
  if (Test-Path -LiteralPath $Destination) {
    throw "Closure already exists: $Destination"
  }
  & robocopy $Source $Destination /E /COPY:DAT /DCOPY:DAT /A-:R /MT:8 /R:1 /W:1 /NFL /NDL /NJH /NP
  if ($LASTEXITCODE -ge 8) {
    throw "Materializing $Source failed."
  }
}

Push-Location -LiteralPath $repo
try {
  $snapshotRoot = Join-Path $PSScriptRoot 'version-stamping\Onboarding'
  $snapshot = Get-Content -LiteralPath (Join-Path $snapshotRoot 'snapshot.json') -Raw | ConvertFrom-Json
  $expectedFiles = @($snapshot.files | ForEach-Object name | Sort-Object)
  $actualFiles = @(Get-ChildItem -LiteralPath $snapshotRoot -File -Recurse -Force |
    Where-Object Name -NE 'snapshot.json' | ForEach-Object { [IO.Path]::GetRelativePath($snapshotRoot, $_.FullName) } | Sort-Object)
  if (($expectedFiles -join "`n") -cne ($actualFiles -join "`n")) {
    throw 'Onboarding snapshot file set does not match its provenance manifest.'
  }
  foreach ($file in $snapshot.files) {
    if ([IO.Path]::GetFileName($file.name) -cne $file.name) { throw 'Invalid onboarding snapshot filename.' }
    if ((Get-FileHash -LiteralPath (Join-Path $snapshotRoot $file.name) -Algorithm SHA256).Hash -cne $file.sha256) {
      throw "Onboarding source snapshot changed: $($file.name)"
    }
  }
  $tool = & (Join-Path $PSScriptRoot 'Initialize-VersionStampTool.ps1') -VerifyOnly -Configuration $Configuration
  if (!(Test-Path -LiteralPath $hostDll)) {
    Invoke-Logged 'host-build' @('build', (Join-Path $PSScriptRoot 'version-stamping\VersionStamp.Host.csproj'),
      '-c', 'Release', '-o', $hostOutput, "-bl:$(Join-Path $evidence 'host-build.binlog')")
  }
  if ($FinalizeSourceLink -and $Mode -eq 'Stamp') {
    $proofOutput = Join-Path $scratch 'source-link-proof'
    $proofDll = Join-Path $proofOutput 'RoslynProof.dll'
    if (!(Test-Path -LiteralPath $proofDll)) {
      Invoke-Logged 'source-link-proof-build' @('build',
        (Join-Path $PSScriptRoot 'version-stamping\SourceLinkProof\RoslynProof.csproj'),
        '-c', 'Release', '-o', $proofOutput, "-bl:$(Join-Path $evidence 'source-link-proof-build.binlog')")
    }
  }
  if ($Mode -eq 'CaptureProducers') {
    $name = if ($ProducerStage -eq 'Reference') { 'VersionStampReference.binlog' } else { 'VersionStampMarkers.binlog' }
    $commands = Join-Path $evidence "$ProducerStage.producer-commands.json"
    $sdk = Join-Path $evidence "$ProducerStage.sdk-producers.json"
    Invoke-Logged "producer-commands-$ProducerStage" @($hostDll, 'producer-commands',
      (Join-Path (Split-Path $evidence) $name), $components.VSSetup, $commands)
    $log = Join-Path $evidence "capture-sdk-$ProducerStage.log"
    & (Join-Path $PSScriptRoot 'version-stamping\CaptureSdkEvidence.ps1') -CommandsFile $commands `
      -OutputDirectory (Join-Path $scratch "producer-$ProducerStage") -EvidenceFile $sdk *> $log
    if ($LASTEXITCODE) { throw "SDK producer capture failed. See $log" }
    Invoke-Logged "capture-swix-$ProducerStage" @($hostDll, 'capture-swix', $commands, $sdk,
      (Join-Path $evidence "$ProducerStage.producers.json"))
    exit 0
  }
  if ($Mode -eq 'Reference') {
    $emptyValues = Join-Path $evidence 'reference-values.json'
    '{}' | Set-Content -LiteralPath $emptyValues
    foreach ($component in $components.Keys) {
      $reference = Join-Path $scratch "reference-$component"
      Copy-Closure $components[$component] $reference
      Invoke-Logged "reference-inventory-$component" @($hostDll, 'inventory', $reference, $emptyValues,
        (Join-Path $evidence "$component.reference-inventory.json"))
      if ($component -eq 'VSSetup') {
        $inventory = Join-Path $evidence "$component.reference-inventory.json"
        Invoke-Logged 'bind-reference-producers' @($hostDll, 'bind-producers', $inventory,
          (Join-Path $evidence 'Reference.producers.json'), "$inventory.producers.json")
      }
    }
    exit 0
  }

  if ($Mode -eq 'SnapshotSigned') {
    # The ordinary outputs are signed in place, so keep a copy before the marker build replaces them.
    foreach ($component in $components.Keys) {
      Copy-Closure $components[$component] (Join-Path $scratch "signed-reference-$component")
    }
    exit 0
  }

  if ($Mode -eq 'VerifySigned') {
    foreach ($component in $components.Keys) {
      Invoke-Logged "verify-signed-$component" @($hostDll, 'verify-signed', $components[$component],
        (Join-Path $evidence "$component.signing-baseline.json"), (Join-Path $evidence "$component.signed-verification.json"))
    }
    Write-Host 'VERSIONSTAMP_SIGNED_VERIFICATION=PASS'
    exit 0
  }

  if ($Mode -eq 'PrepareSigning') {
    foreach ($component in $components.Keys) {
      Invoke-Logged "signing-baseline-$component" @($hostDll, 'inventory', $components[$component],
        (Join-Path $evidence 'reference-values.json'), (Join-Path $evidence "$component.signing-baseline.json"))
    }
    exit 0
  }

  if ($Mode -eq 'VerifyInstallers') {
    Invoke-Logged 'verify-installers' @($hostDll, 'verify-installers',
      (Join-Path $repo "artifacts\VSSetup\$Configuration\Insertion"),
      (Join-Path $evidence 'installer-manifests.json'), (Join-Path $evidence 'installer-verification.json'))
    exit 0
  }

  if ($Mode -eq 'Compare') {
    # Compare every component before failing so one run reports all of its differences.
    $failed = @()
    foreach ($component in $components.Keys) {
      try {
        $actualInventory = Join-Path $evidence "$component.verification.json.inventory.json"
        if ($component -eq 'VSSetup') {
          $actualInventory = Join-Path $evidence 'VSSetup.comparison-inventory.json'
          Invoke-Logged 'comparison-inventory-VSSetup' @($hostDll, 'inventory', $components[$component],
            (Join-Path $evidence 'reference-values.json'), $actualInventory)
          Copy-Item -LiteralPath (Join-Path $evidence 'VSSetup.marker-inventory.json.producers.json') `
            -Destination "$actualInventory.producers.json"
        }
        Invoke-Logged "compare-$component" @($hostDll, 'compare',
          (Join-Path $evidence "$component.reference-inventory.json"),
          $actualInventory, (Join-Path $evidence "$component.comparison.json"))
      }
      catch {
        Write-Host "##vso[task.logissue type=error]Comparing $component failed: $($_.Exception.Message)"
        $failed += $component
      }
    }
    if ($failed) {
      throw "Comparison failed for: $($failed -join ', ')"
    }
    exit 0
  }

  if ($Mode -eq 'RawDiff') {
    # Report only: measures how far stamped outputs are from byte identity with the ordinary
    # build, attributed to PE and PDB regions. It never decides equivalence.
    foreach ($component in $components.Keys) {
      try {
        $prefix = if ($Signed) { 'signed-' } else { '' }
        $reference = Join-Path $scratch "$($prefix)reference-$component"
        if (!(Test-Path -LiteralPath $reference -PathType Container)) {
          throw "The ordinary reference closure is missing: $reference"
        }
        Invoke-Logged "$($prefix)raw-diff-$component" @($hostDll, 'raw-diff', $reference, $components[$component],
          (Join-Path $evidence "$component.$($prefix)raw-differences.json"))
      }
      catch {
        Write-Host "##vso[task.logissue type=warning]Raw byte differences for $component are unavailable: $($_.Exception.Message)"
      }
    }
    exit 0
  }

  if ($Mode -eq 'RecomputeIdentity') {
    # Runs on the applied outputs after stamping, so the comparison inventories are refreshed to
    # describe the final bytes.
    $request = Join-Path $scratch 'identity-request.json'
    [ordered]@{
      repoRoot = $repo
      values = (Join-Path $evidence 'values.json')
      roots = @($components.Values)
      referenceRoot = (Join-Path $scratch 'reference-bin')
    } | ConvertTo-Json | Set-Content -LiteralPath $request -Encoding utf8
    Invoke-Logged 'recompute-identity' @($hostDll, 'recompute-identity', $request,
      (Join-Path $scratch 'identity'), (Join-Path $evidence 'identity-recompute.json'))
    $emptyValues = Join-Path $evidence 'identity-empty-values.json'
    '{}' | Set-Content -LiteralPath $emptyValues -Encoding utf8
    foreach ($component in @('bin', 'packages')) {
      Invoke-Logged "identity-inventory-$component" @($hostDll, 'inventory', $components[$component], $emptyValues,
        (Join-Path $evidence "$component.verification.json.inventory.json"))
    }
    exit 0
  }

  $valuesPath = Join-Path $evidence 'values.json'
  Invoke-Logged 'producer-values' @($hostDll, 'values', (Join-Path $repo 'artifacts\obj'), $valuesPath,
    (Join-Path $evidence 'producer-values.json'))
  $values = Get-Content -LiteralPath $valuesPath -Raw | ConvertFrom-Json -AsHashtable
  $producers = Get-Content -LiteralPath (Join-Path $evidence 'producer-values.json') -Raw | ConvertFrom-Json
  $totalSurfaces = 0
  $r2rCount = 0
  foreach ($component in $components.Keys) {
    $closure = Join-Path $scratch "stamp-$component"
    Copy-Closure $components[$component] $closure
    $inventory = Join-Path $evidence "$component.marker-inventory.json"
    Invoke-Logged "inventory-$component" @($hostDll, 'inventory', $closure, $valuesPath, $inventory)
    if ($component -eq 'VSSetup') {
      Invoke-Logged 'bind-marker-producers' @($hostDll, 'bind-producers', $inventory,
        (Join-Path $evidence 'Marker.producers.json'), "$inventory.producers.json")
    }
    $artifacts = Get-Content -LiteralPath $inventory -Raw | ConvertFrom-Json
    $totalSurfaces += ($artifacts | ForEach-Object { @($_.Expected.PSObject.Properties).Count } | Measure-Object -Sum).Sum
    $r2rCount += @($artifacts | Where-Object { $_.Facts -and $_.Facts.NonWindowsPe -and @($_.Expected.PSObject.Properties).Count -gt 0 }).Count
    $config = Get-Content -LiteralPath (Join-Path $PSScriptRoot "version-stamping\rules\$component.json") -Raw | ConvertFrom-Json
    # Rules name the default long markers; builds that used other markers recorded them as values.
    foreach ($edit in @($config.operations | ForEach-Object edits)) {
      if ($values.ContainsKey($edit.valueKey + 'Marker')) {
        $edit.markerText = $values[$edit.valueKey + 'Marker']
      }
    }
    $config.operations = @($config.operations | Where-Object {
      @($_.edits | Where-Object { !$values.ContainsKey($_.valueKey) }).Count -eq 0
    })
    if ($values.ContainsKey('CompilerCommitHash')) {
      foreach ($ruleset in $config.rulesets) {
        $commitRules = @()
        foreach ($rule in $ruleset.rules) {
          if ('isManagedPE' -notin $rule.PSObject.Properties.Name -or $rule.isManagedPE -ne $true) {
            continue
          }
          $files = @($rule.fileNames | Where-Object { $_ -in $producers.compilerCommitAssemblies })
          if ($files.Count -eq 0) {
            continue
          }
          $name = $rule.operation + 'CompilerCommit'
          if ($name -notin $config.operations.name) {
            $operation = $config.operations | Where-Object name -EQ $rule.operation |
              ConvertTo-Json -Depth 30 | ConvertFrom-Json
            $operation.name = $name
            $operation.edits += [pscustomobject]@{
              handler = 'customAttrBlob'
              markerText = 'STAMP-COMMIT-wwwwwwwwwwwwwwwwwwwwwwwwwww'
              valueKey = 'CompilerCommitHash'
              memberLocator = @{ attributeType = 'Microsoft.CodeAnalysis.CommitHashAttribute'; fixedArgIndex = 0 }
            }
            $config.operations += $operation
          }
          $commitRule = $rule | ConvertTo-Json -Depth 30 | ConvertFrom-Json
          $commitRule.operation = $name
          $commitRule.fileNames = $files
          $commitRules += $commitRule
          $rule.fileNames = @($rule.fileNames | Where-Object { $_ -notin $files })
        }
        $ruleset.rules = @($ruleset.rules | Where-Object { $_.fileNames.Count -gt 0 }) + $commitRules
      }
    }
    $names = @($config.operations | ForEach-Object name)
    foreach ($ruleset in $config.rulesets) {
      $ruleset.rules = @($ruleset.rules | Where-Object { $_.operation -in $names })
    }
    $selectedValues = [ordered]@{}
    foreach ($key in @($config.operations | ForEach-Object edits | ForEach-Object valueKey | Sort-Object -Unique)) {
      $selectedValues[$key] = $values[$key]
    }
    $configPath = Join-Path $evidence "$component.config.json"
    $componentValues = Join-Path $evidence "$component.values.json"
    $config | ConvertTo-Json -Depth 30 | Set-Content -LiteralPath $configPath -Encoding utf8
    $selectedValues | ConvertTo-Json | Set-Content -LiteralPath $componentValues -Encoding utf8
    Invoke-Logged "stamp-$component" @($tool, 'stamp', '--closure', $closure, '--config', $configPath,
      '--values', $componentValues, '--work', (Join-Path $scratch "work-$component"),
      '--report', (Join-Path $evidence "$component.stamp.json"))
    Invoke-Logged "verify-$component" @($hostDll, 'verify', $closure, $inventory,
      (Join-Path $evidence "$component.verification.json"))
    if (!$FinalizeSourceLink -and !$PreserveCompilerOutputs) {
      Invoke-Logged "apply-$component" @($hostDll, 'apply', $closure, $components[$component], $inventory)
    }
  }
  if ($IdentityRecompute -eq 'Stamper' -and !$FinalizeSourceLink) {
    throw 'Stamper identity recompute runs over the combined SourceLink closure and requires -FinalizeSourceLink.'
  }
  if ($FinalizeSourceLink) {
    $combined = Join-Path $scratch 'source-link-closure'
    if (Test-Path -LiteralPath $combined) { throw "SourceLink closure already exists: $combined" }
    [void][IO.Directory]::CreateDirectory($combined)
    foreach ($component in $components.Keys) {
      [IO.Directory]::Move((Join-Path $scratch "stamp-$component"), (Join-Path $combined $component))
    }
    $sourceWork = Join-Path $scratch 'source-link-work'
    try {
      & (Join-Path $PSScriptRoot 'Finalize-SourceLinkExperiment.ps1') -ClosureRoot $combined `
        -WorkRoot $sourceWork -ObjectRoot (Join-Path $repo 'artifacts\obj') -ToolPath $tool `
        -InspectorPath $hostDll -ProofPath $proofDll -DotNetPath $dotnet
    } finally {
      $sourceEvidence = Join-Path $evidence 'SourceLink'
      [void][IO.Directory]::CreateDirectory($sourceEvidence)
      foreach ($file in @('proof.json', 'expected-coverage.json', 'stamp-report.json', 'source-config.json', 'source-values.json')) {
        $path = Join-Path $sourceWork $file
        if (Test-Path -LiteralPath $path) {
          Copy-Item -LiteralPath $path -Destination (Join-Path $sourceEvidence $file)
        }
      }
    }
    if ($IdentityRecompute -eq 'Stamper') {
      $identityReport = Join-Path $evidence 'identity-recompute.json'
      $identity = Get-IdentityReplacements (Get-Content -LiteralPath $valuesPath -Raw | ConvertFrom-Json -AsHashtable)
      if ($identity.ContainsKey('skipped')) {
        @{ Skipped = $identity.skipped } | ConvertTo-Json | Set-Content -LiteralPath $identityReport -Encoding utf8
        Write-Host "IDENTITY skipped: $($identity.skipped)"
      } else {
        $identityOptions = Join-Path $scratch 'identity-options.json'
        [ordered]@{
          compileOutputRoots = @((Join-Path $repo 'artifacts\obj'))
          sourceRoot = $repo
          replacements = @($identity.replacements)
          fixedVersionReplacements = @($identity.fixedVersionReplacements)
          strongNameKeyFiles = @(Get-StrongNameKeyFiles)
        } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $identityOptions -Encoding utf8
        Invoke-Logged 'stamper-identity' @($tool, 'identity', '--closure', $combined, '--work', (Join-Path $scratch 'identity-work'),
          '--options', $identityOptions, '--report', $identityReport)
      }
    }
    $emptyValues = Join-Path $evidence 'source-link-empty-values.json'
    '{}' | Set-Content -LiteralPath $emptyValues -Encoding utf8
    foreach ($component in $components.Keys) {
      $closure = Join-Path $combined $component
      Invoke-Logged "source-link-inventory-$component" @($hostDll, 'inventory', $closure, $emptyValues,
        (Join-Path $evidence "$component.verification.json.inventory.json"))
      if (!$PreserveCompilerOutputs) {
        Invoke-Logged "apply-$component" @($hostDll, 'apply', $closure, $components[$component],
          (Join-Path $evidence "$component.marker-inventory.json"))
      }
    }
  }
  if ($totalSurfaces -le 0 -or ($RequireReadyToRun -and $r2rCount -eq 0)) {
    throw "Stamping proof is incomplete: surfaces=$totalSurfaces, nonWindowsReadyToRun=$r2rCount."
  }
  Write-Host "VERSIONSTAMP_EXPERIMENTAL_STACK=PASS surfaces=$totalSurfaces nonWindowsReadyToRun=$r2rCount sourceLink=$FinalizeSourceLink preserveCompilerOutputs=$PreserveCompilerOutputs"
} finally {
  Pop-Location
}

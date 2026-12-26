[CmdletBinding()]
param(
  [Parameter(Mandatory)][string] $EvidenceRoot,
  [Parameter(Mandatory)][string] $OutputDirectory,
  [string] $JobStatus,
  [string] $OfficialBuildId,
  [string] $OfficialBuildNumber,
  [string] $OfficialSourceVersion,
  [string] $PipelineSourceVersion
)

# Writes a small, always-uploaded summary of a version stamping comparison run. It must not
# assume any earlier step succeeded: whatever evidence exists is summarized, and anything
# missing is reported as not run.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$maxListed = 25
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$haveEvidence = Test-Path -LiteralPath $EvidenceRoot -PathType Container

# Comparison results, stamp reports, values, and step logs are small. The inventories are
# hundreds of megabytes and are only uploaded with the full evidence when a run fails.
if ($haveEvidence) {
  $details = Join-Path $OutputDirectory 'details'
  [void][IO.Directory]::CreateDirectory($details)
  Get-ChildItem -LiteralPath $EvidenceRoot -Recurse -File |
    Where-Object {
      ($_.Name -like '*.comparison.json' -or $_.Name -like '*raw-differences.json' -or $_.Name -like '*.stamp.json' -or
       $_.Name -eq 'identity-recompute.json' -or
       $_.Name -eq 'stamp-report.json' -or $_.Name -eq 'values.json' -or $_.Name -eq 'producer-values.json' -or $_.Extension -eq '.log') -and
      $_.Length -lt 5MB
    } |
    ForEach-Object {
      $relative = [IO.Path]::GetRelativePath($EvidenceRoot, $_.FullName)
      $destination = Join-Path $details $relative
      [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
      Copy-Item -LiteralPath $_.FullName -Destination $destination
    }
}

function Read-Json([string] $Path) {
  if (Test-Path -LiteralPath $Path -PathType Leaf) { Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json } else { $null }
}

$comparisons = foreach ($component in 'bin', 'packages', 'VSSetup') {
  $result = if ($haveEvidence) { Read-Json (Join-Path $EvidenceRoot "$component.comparison.json") } else { $null }
  # Assigned outside an if expression, which would unroll an empty or single-item array.
  $differences = @()
  if ($result) { $differences = @($result.differences) }
  [pscustomobject]@{
    Component = $component
    Status = if (!$result) { 'not compared' } elseif ($result.success) { 'equivalent' } else { 'DIFFERENT' }
    Leaves = if ($result) { $result.leaves } else { $null }
    Differences = $differences
    Accepted = if ($result) { @($result.acceptedDifferences).Count } else { $null }
  }
}

$stamps = @()
if ($haveEvidence) {
  $reports = @(Get-ChildItem -LiteralPath $EvidenceRoot -Filter '*.stamp.json' -File) +
    @(Get-ChildItem -LiteralPath $EvidenceRoot -Filter 'stamp-report.json' -File -Recurse)
  $stamps = foreach ($file in $reports) {
    $report = Read-Json $file.FullName
    $errors = @()
    if ($report.PSObject.Properties['errors']) { $errors = @($report.errors) }
    [pscustomobject]@{
      Name = if ($file.Name -eq 'stamp-report.json') { 'SourceLink' } else { $file.Name -replace '\.stamp\.json$', '' }
      Success = $report.success
      Files = $report.stampedFileCount
      Edits = $report.stampedEditCount
      Errors = $errors
    }
  }
}

$allCompared = @($comparisons | Where-Object Status -eq 'not compared').Count -eq 0
$equivalent = $allCompared -and @($comparisons | Where-Object Status -eq 'DIFFERENT').Count -eq 0
$verdict = if ($equivalent -and $JobStatus -in @('Succeeded', 'SucceededWithIssues')) { 'PASS' } elseif ($equivalent) { "COMPARED EQUIVALENT, but the job status is $JobStatus" } else { 'FAIL' }
$officialReport = Read-Json (Join-Path $OutputDirectory 'official-comparison.json')
function Read-RawReports([string] $Suffix) {
  foreach ($component in 'bin', 'packages', 'VSSetup') {
    $report = if ($haveEvidence) { Read-Json (Join-Path $EvidenceRoot "$component.$Suffix.json") } else { $null }
    if ($report) { [pscustomobject]@{ Component = $component; Report = $report } }
  }
}
$rawReports = @(Read-RawReports 'raw-differences')
$signedRawReports = @(Read-RawReports 'signed-raw-differences')

function Add-RawSection([Text.StringBuilder] $Builder, [object[]] $Reports, [string] $Suffix) {
  if (!$Reports) {
    [void]$Builder.AppendLine('Not run or no report produced. See the pipeline logs.')
    return
  }
  $regions = @{}
  foreach ($raw in $Reports) {
    foreach ($region in $raw.Report.Regions.PSObject.Properties) {
      if (!$regions.ContainsKey($region.Name)) { $regions[$region.Name] = [pscustomobject]@{ Name = $region.Name; Leaves = 0; Bytes = 0 } }
      $regions[$region.Name].Leaves += $region.Value.Leaves
      $regions[$region.Name].Bytes += $region.Value.Bytes
    }
  }
  [void]$Builder.AppendLine('| Output | Leaves | Identical | Different | Signatures only | Length changed |')
  [void]$Builder.AppendLine('|---|---|---|---|---|---|')
  foreach ($raw in $Reports) {
    $lengthChanged = 0
    foreach ($kind in $raw.Report.Kinds.PSObject.Properties) { $lengthChanged += $kind.Value.LengthChanged }
    $signatureOnly = if ($raw.Report.PSObject.Properties['SignatureOnly']) { $raw.Report.SignatureOnly } else { '' }
    [void]$Builder.AppendLine("| $($raw.Component) | $($raw.Report.Leaves) | $($raw.Report.Identical) | $($raw.Report.Different) | $signatureOnly | $lengthChanged |")
  }
  [void]$Builder.AppendLine()
  [void]$Builder.AppendLine('| Region | Leaves | Bytes |')
  [void]$Builder.AppendLine('|---|---|---|')
  foreach ($region in $regions.Values | Sort-Object -Property @{ Expression = 'Leaves'; Descending = $true }, Name | Select-Object -First $maxListed) {
    [void]$Builder.AppendLine("| $($region.Name) | $($region.Leaves) | $($region.Bytes) |")
  }
  [void]$Builder.AppendLine()
  [void]$Builder.AppendLine("Per-leaf regions and examples are in ``details/<output>.$Suffix.json``.")
}

$identity = if ($haveEvidence) { Read-Json (Join-Path $EvidenceRoot 'identity-recompute.json') } else { $null }

$md = [Text.StringBuilder]::new()
[void]$md.AppendLine("# Version stamping comparison: $verdict")
[void]$md.AppendLine()
[void]$md.AppendLine("- Official build: $OfficialBuildId ($OfficialBuildNumber), main @ $OfficialSourceVersion")
[void]$md.AppendLine("- Version stamping changes: $env:BUILD_SOURCEBRANCH @ $PipelineSourceVersion")
[void]$md.AppendLine("- This run: $env:BUILD_BUILDID ($env:BUILD_BUILDNUMBER), job status $JobStatus")
[void]$md.AppendLine()
[void]$md.AppendLine('| Output | Result | Files compared | Differences | Accepted differences |')
[void]$md.AppendLine('|---|---|---|---|---|')
foreach ($c in $comparisons) {
  [void]$md.AppendLine("| $($c.Component) | $($c.Status) | $($c.Leaves) | $($c.Differences.Count) | $($c.Accepted) |")
}
[void]$md.AppendLine()
[void]$md.AppendLine('## Official artifacts (report only)')
[void]$md.AppendLine()
if ($officialReport) {
  [void]$md.AppendLine('Raw binary hashes are not an equivalence verdict: official signing and optimization inputs differ.')
  [void]$md.AppendLine()
  [void]$md.AppendLine('| Artifact | Status | Identical | Different | Official only | Shadow only |')
  [void]$md.AppendLine('|---|---|---|---|---|---|')
  foreach ($artifact in $officialReport.artifacts) {
    [void]$md.AppendLine("| $($artifact.artifact) | $($artifact.status) | $($artifact.identical) | $($artifact.different) | $($artifact.officialOnly) | $($artifact.shadowOnly) |")
  }
  foreach ($artifact in $officialReport.artifacts | Where-Object status -eq 'unavailable') {
    [void]$md.AppendLine()
    [void]$md.AppendLine("$($artifact.artifact): $($artifact.reason)")
  }
  [void]$md.AppendLine()
  [void]$md.AppendLine('See `official-comparison.json` for counts and example paths; inventory logs describe any failures.')
} else {
  [void]$md.AppendLine('Not run or no report produced. See the pipeline logs.')
}
[void]$md.AppendLine()
[void]$md.AppendLine('## Raw byte differences from the ordinary build (report only)')
[void]$md.AppendLine()
[void]$md.AppendLine('Byte identity is not part of the gate. This measures how far stamped outputs are from it before signing; each differing byte is attributed to the first matching PE or PDB region.')
[void]$md.AppendLine()
Add-RawSection $md $rawReports 'raw-differences'
[void]$md.AppendLine()
[void]$md.AppendLine('## Raw byte differences after signing both builds (report only)')
[void]$md.AppendLine()
[void]$md.AppendLine('Both builds are test-signed with the same signer. Authenticode and package signatures carry signing times, so "Signatures only" counts leaves whose remaining differences are all signature bytes.')
[void]$md.AppendLine()
Add-RawSection $md $signedRawReports 'signed-raw-differences'
[void]$md.AppendLine()
[void]$md.AppendLine('## Identity recompute')
[void]$md.AppendLine()
if (!$identity) {
  [void]$md.AppendLine('Not run.')
} elseif ($identity.PSObject.Properties['Skipped'] -and $identity.Skipped) {
  [void]$md.AppendLine("Skipped: $($identity.Skipped)")
} else {
  [void]$md.AppendLine('| Measure | Count |')
  [void]$md.AppendLine('|---|---|')
  foreach ($property in $identity.PSObject.Properties | Where-Object { $_.Value -is [int] -or $_.Value -is [long] }) {
    [void]$md.AppendLine("| $($property.Name) | $($property.Value) |")
  }
  # The host recompute also checks itself against the ordinary build; the stamper does not.
  if ($identity.PSObject.Properties['ReferenceVerification'] -and $identity.ReferenceVerification) {
    $v = $identity.ReferenceVerification
    [void]$md.AppendLine()
    [void]$md.AppendLine("Ordinary build self-check: MVIDs reproduced $($v.PeReproduced)/$($v.PeChecked), PDB IDs reproduced $($v.PdbReproduced)/$($v.PdbChecked).")
  }
  [void]$md.AppendLine()
  [void]$md.AppendLine('Examples per category are in `details/identity-recompute.json`.')
}
if ($stamps) {
  [void]$md.AppendLine()
  [void]$md.AppendLine('| Stamp | Result | Files | Edits | Errors |')
  [void]$md.AppendLine('|---|---|---|---|---|')
  foreach ($s in $stamps) {
    [void]$md.AppendLine("| $($s.Name) | $(if ($s.Success) { 'succeeded' } else { 'FAILED' }) | $($s.Files) | $($s.Edits) | $($s.Errors.Count) |")
  }
} else {
  [void]$md.AppendLine()
  [void]$md.AppendLine('Stamping did not run.')
}
foreach ($s in $stamps | Where-Object { $_.Errors.Count }) {
  [void]$md.AppendLine()
  [void]$md.AppendLine("## $($s.Name) stamp errors")
  foreach ($e in $s.Errors | Select-Object -First $maxListed) {
    [void]$md.AppendLine("- ``$($e.code)`` $($e.logicalPath): $($e.message)")
  }
}
foreach ($c in $comparisons | Where-Object { $_.Differences.Count }) {
  [void]$md.AppendLine()
  [void]$md.AppendLine("## $($c.Component) differences (first $([Math]::Min($maxListed, $c.Differences.Count)) of $($c.Differences.Count); all in details/$($c.Component).comparison.json)")
  foreach ($d in $c.Differences | Select-Object -First $maxListed) {
    $text = if ($d -is [string]) { $d } else { $d | ConvertTo-Json -Compress -Depth 6 }
    [void]$md.AppendLine("- $text")
  }
}
if (!$haveEvidence) {
  [void]$md.AppendLine()
  [void]$md.AppendLine('No comparison evidence was produced. See the pipeline logs.')
}

$summaryPath = Join-Path $OutputDirectory 'summary.md'
Set-Content -LiteralPath $summaryPath -Value $md.ToString() -Encoding utf8
[ordered]@{
  verdict = $verdict
  jobStatus = $JobStatus
  official = [ordered]@{ buildId = $OfficialBuildId; buildNumber = $OfficialBuildNumber; sourceVersion = $OfficialSourceVersion }
  pipelineSourceVersion = $PipelineSourceVersion
  comparisons = @($comparisons | ForEach-Object { [ordered]@{ component = $_.Component; status = $_.Status; leaves = $_.Leaves; differences = $_.Differences.Count; accepted = $_.Accepted } })
  rawDifferences = @($rawReports | ForEach-Object { [ordered]@{ component = $_.Component; leaves = $_.Report.Leaves; identical = $_.Report.Identical; different = $_.Report.Different } })
  signedRawDifferences = @($signedRawReports | ForEach-Object { [ordered]@{ component = $_.Component; leaves = $_.Report.Leaves; identical = $_.Report.Identical; different = $_.Report.Different; signatureOnly = $_.Report.SignatureOnly } })
  stamps = @($stamps | ForEach-Object { [ordered]@{ name = $_.Name; success = $_.Success; files = $_.Files; edits = $_.Edits; errors = $_.Errors.Count } })
} | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $OutputDirectory 'summary.json') -Encoding utf8

Get-Content -LiteralPath $summaryPath | Write-Host
Write-Host "##vso[task.uploadsummary]$summaryPath"

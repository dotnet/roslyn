[CmdletBinding()]
param(
  [string] $PackageDirectory,
  [switch] $VerifyOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stack = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'version-stamping\experimental-stack.json') -Raw | ConvertFrom-Json
if (!$PackageDirectory) {
  $PackageDirectory = Join-Path $PSScriptRoot 'version-stamping\experimental-packages'
}
$root = Join-Path $repo 'artifacts\tmp\versionstamp\producer'
$packages = @($stack.packages | Where-Object role -EQ producer | Sort-Object id)
if ($packages.Count -ne 4 -or @($packages.version | Sort-Object -Unique).Count -ne 1) {
  throw 'Expected one consistent four-package SourceLink producer set.'
}
$props = [Text.StringBuilder]::new('<Project><PropertyGroup><SuppressImplicitGitSourceLink>true</SuppressImplicitGitSourceLink></PropertyGroup>')
$targets = [Text.StringBuilder]::new('<Project>')
foreach ($package in $packages) {
  if ([IO.Path]::GetFileName($package.file) -cne $package.file) { throw 'Invalid producer package filename.' }
  $path = Join-Path $PackageDirectory $package.file
  if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $package.sha256) {
    throw "Producer package does not match the pinned candidate: $($package.file)"
  }
  $destination = Join-Path $root $package.id
  if (!$VerifyOnly -and !(Test-Path -LiteralPath $destination)) {
    [IO.Compression.ZipFile]::ExtractToDirectory($path, $destination)
  }
  $archive = [IO.Compression.ZipFile]::OpenRead($path)
  try {
    $files = 0
    foreach ($entry in $archive.Entries) {
      if ($entry.FullName.EndsWith('/')) { continue }
      $stream = $entry.Open()
      try { $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
      finally { $stream.Dispose() }
      $materialized = Join-Path $destination $entry.FullName.Replace('/', '\')
      if ((Get-FileHash -LiteralPath $materialized -Algorithm SHA256).Hash -cne $expected) {
        throw "Producer materialization differs from the package: $($package.id)/$($entry.FullName)"
      }
      $files++
    }
    if (@(Get-ChildItem -LiteralPath $destination -File -Recurse -Force).Count -ne $files) {
      throw "Unexpected files in the producer materialization: $($package.id)"
    }
  } finally {
    $archive.Dispose()
  }
  $build = Join-Path $destination 'build'
  $propertyFile = Join-Path $build "$($package.id).props"
  if (!(Test-Path -LiteralPath $propertyFile)) { throw "Producer props are missing: $propertyFile" }
  [void]$props.Append("<Import Project=""$([Security.SecurityElement]::Escape($propertyFile))"" />")
  $targetFile = Join-Path $build "$($package.id).targets"
  $outerFile = Join-Path $destination "buildMultiTargeting\$($package.id).targets"
  if (!(Test-Path -LiteralPath $targetFile)) { throw "Producer targets are missing: $targetFile" }
  $condition = if (Test-Path -LiteralPath $outerFile) { "'`$(IsCrossTargetingBuild)' != 'true'" } else { '' }
  [void]$targets.Append("<Import Project=""$([Security.SecurityElement]::Escape($targetFile))"" Condition=""$condition"" />")
  if (Test-Path -LiteralPath $outerFile) {
    [void]$targets.Append("<Import Project=""$([Security.SecurityElement]::Escape($outerFile))"" Condition=""'`$(IsCrossTargetingBuild)' == 'true'"" />")
  }
}
[void]$props.Append('</Project>')
[void]$targets.Append('</Project>')
foreach ($file in @(
  @{ path = (Join-Path (Split-Path $root) 'SourceLinkExperiment.props'); content = $props.ToString() },
  @{ path = (Join-Path (Split-Path $root) 'SourceLinkExperiment.targets'); content = $targets.ToString() }
)) {
  if ($VerifyOnly) {
    if ([IO.File]::ReadAllText($file.path) -cne $file.content) { throw "Producer imports were altered: $($file.path)" }
  } else {
    [IO.File]::WriteAllText($file.path, $file.content, [Text.UTF8Encoding]::new($false))
  }
}

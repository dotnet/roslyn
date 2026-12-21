[CmdletBinding()]
param(
  [string] $PackageDirectory,
  [string] $ToolRoot,
  [string] $Configuration = 'Release',
  [switch] $VerifyOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$stack = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'version-stamping\experimental-stack.json') -Raw | ConvertFrom-Json
$stamper = @($stack.packages | Where-Object role -EQ stamper)
if ($stamper.Count -ne 1) { throw 'Expected exactly one experimental stamper package.' }
$pin = $stamper[0]
if (!$PackageDirectory) {
  $PackageDirectory = Join-Path $PSScriptRoot 'version-stamping\experimental-packages'
}
if (!$ToolRoot) {
  $ToolRoot = Join-Path $repo 'artifacts\tmp\versionstamp\tool'
}
foreach ($candidate in $stack.packages) {
  if ([IO.Path]::GetFileName($candidate.file) -cne $candidate.file) {
    throw 'Experimental package names must be plain filenames.'
  }
  $candidatePath = Join-Path $PackageDirectory $candidate.file
  if ((Get-FileHash -LiteralPath $candidatePath -Algorithm SHA256).Hash -cne $candidate.sha256) {
    throw "The experimental package differs from its pinned source: $($candidate.file)"
  }
}
& (Join-Path $PSScriptRoot 'Initialize-SourceLinkProducer.ps1') -PackageDirectory $PackageDirectory -VerifyOnly:$VerifyOnly
$package = Join-Path $PackageDirectory $pin.file
$hash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
if ($hash -ne $pin.sha256) {
  throw 'The experimental tool package differs from its pinned source.'
}
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
  $specs = @($archive.Entries | Where-Object { [IO.Path]::GetExtension($_.FullName) -eq '.nuspec' })
  if ($specs.Count -ne 1) {
    throw 'The PR tool package must contain exactly one NuGet specification.'
  }
  $reader = [IO.StreamReader]::new($specs[0].Open())
  try {
    [xml] $spec = $reader.ReadToEnd()
  } finally {
    $reader.Dispose()
  }
  if ($spec.package.metadata.id -ne $pin.id -or $spec.package.metadata.version -ne $pin.version `
      -or $spec.package.metadata.repository.commit -ne $pin.sourceCommit) {
    throw 'The experimental tool package identity or source commit differs from the pinned source.'
  }
  $required = @('VersionStamp.Tool.dll', 'VersionStamp.Tool.deps.json', 'VersionStamp.Tool.runtimeconfig.json',
    'VersionStamp.Core.dll', 'Microsoft.DotNet.RecursiveSigning.dll')
  foreach ($file in $required) {
    if (!$archive.GetEntry("tools/net10.0/$file")) {
      throw "The PR package is missing its runnable payload: $file"
    }
  }
  if (!$VerifyOnly) {
    if (Test-Path -LiteralPath $ToolRoot) {
      throw "The PR tool materialization already exists: $ToolRoot"
    }
    [IO.Compression.ZipFile]::ExtractToDirectory($package, $ToolRoot)
  }
  $files = [ordered]@{}
  foreach ($entry in $archive.Entries) {
    if ($entry.FullName.EndsWith('/')) {
      continue
    }
    $stream = $entry.Open()
    try {
      $expected = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream))
    } finally {
      $stream.Dispose()
    }
    $path = Join-Path $ToolRoot $entry.FullName.Replace('/', '\')
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ne $expected) {
      throw "The extracted PR tool payload differs from the pinned package: $($entry.FullName)"
    }
    $files[$entry.FullName] = $expected
  }
  if (@(Get-ChildItem -LiteralPath $ToolRoot -File -Recurse -Force).Count -ne $files.Count) {
    throw 'Unexpected files are present in the PR tool materialization.'
  }
  $evidence = Join-Path $repo "artifacts\log\$Configuration\VersionStamp"
  [void][IO.Directory]::CreateDirectory($evidence)
  $commit = & git -C $repo rev-parse HEAD
  if ($LASTEXITCODE -ne 0) {
    throw 'Cannot record the Roslyn source identity.'
  }
  @{
    source = $stack.source
    version = $pin.version
    sourceCommit = $pin.sourceCommit
    producerPackages = @($stack.packages | Where-Object role -EQ producer)
    packageSha256 = $hash
    toolSha256 = $files['tools/net10.0/VersionStamp.Tool.dll']
    roslynCommit = $commit
    verifiedPackageFiles = $files
  } | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $evidence 'package-provenance.json') -Encoding utf8
} finally {
  $archive.Dispose()
}
Write-Output (Join-Path $ToolRoot 'tools\net10.0\VersionStamp.Tool.dll')

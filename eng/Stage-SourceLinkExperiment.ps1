[CmdletBinding()]
param(
  [Parameter(Mandatory)][string] $ProducerDirectory,
  [Parameter(Mandatory)][string] $StamperPackage,
  [Parameter(Mandatory)][string] $HashingPackage,
  [Parameter(Mandatory)][string] $ProducerCommit,
  [Parameter(Mandatory)][string] $StamperCommit
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Join-Path $PSScriptRoot 'version-stamping'
$destination = Join-Path $root 'experimental-packages'
if (Test-Path -LiteralPath $destination) {
  throw "The experimental package directory already exists: $destination"
}
$inputs = @(
  @{ path = $StamperPackage; role = 'stamper'; commit = $StamperCommit }
  @{ path = $HashingPackage; role = 'dependency'; commit = $null }
)
foreach ($package in Get-ChildItem -LiteralPath $ProducerDirectory -Filter *.nupkg -File) {
  $inputs += @{ path = $package.FullName; role = 'producer'; commit = $ProducerCommit }
}
$packages = @()
foreach ($candidate in $inputs) {
  $file = Get-Item -LiteralPath $candidate.path
  $archive = [IO.Compression.ZipFile]::OpenRead($file.FullName)
  try {
    $specs = @($archive.Entries | Where-Object { $_.FullName.EndsWith('.nuspec') })
    if ($specs.Count -ne 1) { throw "Expected one NuGet specification: $($file.Name)" }
    $reader = [IO.StreamReader]::new($specs[0].Open())
    try { [xml] $spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    $commit = [string] $spec.package.metadata.repository.commit
    if ($candidate.commit -and $commit -cne $candidate.commit) {
      throw "Package source differs from the frozen candidate: $($file.Name)"
    }
    $packages += [ordered]@{
      id = [string] $spec.package.metadata.id
      version = [string] $spec.package.metadata.version
      file = $file.Name
      role = $candidate.role
      sourceCommit = $commit
      sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    }
  } finally {
    $archive.Dispose()
  }
}
$required = @('Microsoft.Build.Tasks.Git', 'Microsoft.SourceLink.Common',
  'Microsoft.SourceLink.GitHub', 'Microsoft.SourceLink.AzureRepos.Git')
$actual = @($packages | Where-Object role -EQ producer | ForEach-Object id | Sort-Object)
if (($actual -join "`n") -cne (($required | Sort-Object) -join "`n")) {
  throw 'The producer set must contain the Git, Common, GitHub, and Azure Repos packages.'
}
if (@($packages | Where-Object role -EQ stamper).Count -ne 1 -or $packages.Count -ne 6) {
  throw 'The experimental stack must contain one stamper, four producers, and one dependency.'
}
[void][IO.Directory]::CreateDirectory($destination)
foreach ($candidate in $inputs) {
  Copy-Item -LiteralPath $candidate.path -Destination $destination
}
@{
  source = 'vendored-experimental-packages'
  sourceLinkPullRequest = 'https://github.com/dotnet/sourcelink/pull/1784'
  packages = $packages
} | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $root 'experimental-stack.json') -Encoding utf8
Write-Host "EXPERIMENTAL_STACK packages=$($packages.Count)"

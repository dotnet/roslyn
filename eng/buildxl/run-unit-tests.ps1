#Requires -Version 7.0

<#
.SYNOPSIS
Runs Roslyn unit tests from the outputs of eng\buildxl.ps1.

.DESCRIPTION
Validates that the BuildXL output directory was produced from the current checkout with the requested configuration,
then runs RunTests against it. Test results and logs are written below <output>\TestResults\<Configuration>.
Arguments not bound to a parameter (for example --include, --exclude, --testSet:compiler or --testfilter) are
forwarded to RunTests. The validated artifact path, configuration, and dotnet executable take precedence over
forwarded values; a standalone -- is removed so those values remain parseable.
#>

[CmdletBinding(PositionalBinding = $false)]
param(
  [ValidateSet('Debug', 'Release')]
  [Alias('c')]
  [string] $Configuration = 'Debug',
  [ValidatePattern('^$|^[a-z0-9][a-z0-9-]{0,80}$')]
  [string] $OutputId = '',
  [ValidateSet('core', 'desktop')]
  [string[]] $TestFramework = @('core'),
  [switch] $CI,
  [switch] $AllowStaleRevision,
  [Parameter(ValueFromRemainingArguments = $true)]
  [string[]] $RunTestsArguments = @()
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 2.0

$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$output = if ($OutputId) { Join-Path $repo "artifacts\buildxl-runs\$OutputId" } else { Join-Path $repo 'artifacts\buildxl' }
$toolchainPath = Join-Path $output 'toolchain.json'
if (-not (Test-Path -LiteralPath $toolchainPath -PathType Leaf)) {
  throw "No BuildXL build found at $output. Run eng\buildxl.ps1 first."
}

$toolchain = Get-Content -LiteralPath $toolchainPath -Raw | ConvertFrom-Json
if ($toolchain.Project -ne 'Roslyn.slnx') {
  throw "Unit tests require a successful full Roslyn.slnx build. The last build targeted $($toolchain.Project). Rebuild without -Project."
}

if ($toolchain.Configuration -ne $Configuration) {
  throw "The BuildXL outputs at $output were built for $($toolchain.Configuration), not $Configuration."
}

$revision = (& git -C $repo rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0) {
  throw 'Cannot identify the current source revision.'
}

if ($toolchain.SourceRevision -ne $revision -and -not $AllowStaleRevision) {
  throw "The BuildXL outputs at $output were built from $($toolchain.SourceRevision), not $revision. Rebuild or pass -AllowStaleRevision."
}

# Only test outputs from a successful build; a failed BuildXL build can leave a partial bin directory.
$phasesPath = Join-Path $output 'logs\phase-timings.json'
$phases = if (Test-Path -LiteralPath $phasesPath -PathType Leaf) { Get-Content -LiteralPath $phasesPath -Raw | ConvertFrom-Json } else { $null }
if ($null -eq $phases -or $phases.BuildExitCode -ne 0) {
  throw "The last BuildXL build at $output did not succeed."
}

$dotnet = Join-Path $toolchain.DotNetRoot 'dotnet.exe'
$runTests = Join-Path $output "bin\RunTests\$Configuration\net10.0\RunTests.dll"
foreach ($path in @($dotnet, $runTests)) {
  if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
    throw "Missing $path. Build Roslyn.slnx with eng\buildxl.ps1."
  }
}

$arguments = @($RunTestsArguments | Where-Object { $_ -ne '--' })
foreach ($framework in $TestFramework) {
  $arguments += "--testFramework:$framework"
}

if ($CI) {
  $arguments += '--ci'
}

$arguments += @('--dotnet', $dotnet, '--artifactspath', $output, '--testConfiguration', $Configuration)

$previousDotNetRoot = $env:DOTNET_ROOT
$previousDotNetInstallDir = $env:DOTNET_INSTALL_DIR
$previousMultilevelLookup = $env:DOTNET_MULTILEVEL_LOOKUP
$previousPath = $env:PATH
try {
  $env:DOTNET_ROOT = $toolchain.DotNetRoot
  $env:DOTNET_INSTALL_DIR = $toolchain.DotNetRoot
  $env:DOTNET_MULTILEVEL_LOOKUP = '0'
  $env:PATH = "$($toolchain.DotNetRoot);$env:PATH"
  Write-Host "RunTests: $output ($Configuration)"
  & $dotnet exec $runTests @arguments
  exit $LASTEXITCODE
}
finally {
  $env:DOTNET_ROOT = $previousDotNetRoot
  $env:DOTNET_INSTALL_DIR = $previousDotNetInstallDir
  $env:DOTNET_MULTILEVEL_LOOKUP = $previousMultilevelLookup
  $env:PATH = $previousPath
}

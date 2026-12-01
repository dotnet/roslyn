#Requires -Version 7.0

# Exercises build/test provenance checks using an isolated copy of the metadata from a successful full build.
[CmdletBinding(PositionalBinding = $false)]
param(
  [ValidateSet('Debug', 'Release')]
  [string] $Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 2.0

$repo = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$buildOutput = Join-Path $repo 'artifacts\buildxl'
$toolchain = Get-Content -LiteralPath (Join-Path $buildOutput 'toolchain.json') -Raw | ConvertFrom-Json
$phases = Get-Content -LiteralPath (Join-Path $buildOutput 'logs\phase-timings.json') -Raw | ConvertFrom-Json
if ($toolchain.Project -ne 'Roslyn.slnx' -or $toolchain.Configuration -ne $Configuration -or $phases.BuildExitCode -ne 0) {
  throw 'Build Roslyn.slnx successfully with the requested configuration before running these checks.'
}

$id = "validation-$([Guid]::NewGuid().ToString('N'))"
$fixture = Join-Path $repo "artifacts\buildxl-runs\$id"
$prepareId = "$id-prepare"
$prepareOutput = Join-Path $repo "artifacts\buildxl-runs\$prepareId"
$bin = Join-Path $fixture 'bin'
$pwsh = Join-Path $PSHOME 'pwsh.exe'
$runner = Join-Path $PSScriptRoot 'run-unit-tests.ps1'

function Test-Runner([string] $Name, [int] $ExitCode, [string] $Message) {
  $toolchain | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fixture 'toolchain.json')
  $phases | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'logs\phase-timings.json')
  $output = (& $pwsh -NoProfile -File $runner -Configuration $Configuration -OutputId $id '--help' 2>&1) -join "`n"
  if ($LASTEXITCODE -ne $ExitCode -or -not $output.Contains($Message, [StringComparison]::Ordinal)) {
    throw "${Name}: expected exit $ExitCode and '$Message', got exit ${LASTEXITCODE}:`n$output"
  }

  Write-Host "Passed: $Name"
}

try {
  # PrepareOnly must finish writing metadata even when the pinned runtimes are already installed.
  $output = (& $pwsh -NoProfile -File (Join-Path $repo 'eng\buildxl.ps1') -Configuration $Configuration -OutputId $prepareId -PrepareOnly -SkipRestore 2>&1) -join "`n"
  if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath (Join-Path $prepareOutput 'toolchain.json'))) {
    throw "Preparing an existing toolchain did not complete:`n$output"
  }
  Write-Host 'Passed: preparing an existing toolchain'

  New-Item -ItemType Directory -Path (Join-Path $fixture 'logs') -Force | Out-Null
  New-Item -ItemType Junction -Path $bin -Target (Join-Path $buildOutput 'bin') | Out-Null
  Test-Runner 'successful full build' 0 'Usage: RunTests'

  $toolchain.Project = 'src\Tools\RunTests\RunTests.csproj'
  Test-Runner 'partial build cannot certify old test binaries' 1 'Unit tests require a successful full Roslyn.slnx build'
  $toolchain.Project = 'Roslyn.slnx'

  $phases.BuildExitCode = 1
  Test-Runner 'failed build' 1 'did not succeed'
  $phases.BuildExitCode = 0

  $toolchain.Configuration = if ($Configuration -eq 'Debug') { 'Release' } else { 'Debug' }
  Test-Runner 'configuration mismatch' 1 "not $Configuration"
  $toolchain.Configuration = $Configuration

  $toolchain.SourceRevision = '0000000000000000000000000000000000000000'
  Test-Runner 'revision mismatch' 1 'Rebuild or pass -AllowStaleRevision'
}
finally {
  # Remove the junction before deleting fixture metadata; never traverse the real build outputs.
  if (Test-Path -LiteralPath $bin) {
    [IO.Directory]::Delete($bin)
  }
  foreach ($path in @($fixture, $prepareOutput)) {
    if (Test-Path -LiteralPath $path) {
      Remove-Item -LiteralPath $path -Recurse -Force
    }
  }
}

exit 0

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

function Test-Runner(
  [string] $Name,
  [int] $ExitCode,
  [string] $Message,
  [string[]] $Arguments = @('--help'),
  [string] $ExpectedPath
) {
  $toolchain | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $fixture 'toolchain.json')
  $phases | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $fixture 'logs\phase-timings.json')
  $payload = @{
    Runner = $runner
    Configuration = $Configuration
    OutputId = $id
    Arguments = $Arguments
  } | ConvertTo-Json -Compress
  $encodedPayload = [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($payload))
  $command = @'
$payload = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String("PAYLOAD")) | ConvertFrom-Json -AsHashtable
$runnerPath = [string] $payload['Runner']
$configuration = [string] $payload['Configuration']
$outputId = [string] $payload['OutputId']
$arguments = [string[]] $payload['Arguments']
& $runnerPath -Configuration $configuration -OutputId $outputId -RunTestsArguments $arguments
'@.Replace('PAYLOAD', $encodedPayload)
  $encodedCommand = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
  $stdoutPath = Join-Path $fixture 'runner.stdout'
  $stderrPath = Join-Path $fixture 'runner.stderr'
  $process = Start-Process -FilePath $pwsh -ArgumentList @('-NoProfile', '-EncodedCommand', $encodedCommand) `
    -Wait -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
  $output = (Get-Content -LiteralPath $stdoutPath -Raw) + (Get-Content -LiteralPath $stderrPath -Raw)
  $actualExitCode = $process.ExitCode
  $exitMatches = if ($ExitCode -eq -1) { $actualExitCode -ne 0 } else { $actualExitCode -eq $ExitCode }
  if (-not $exitMatches -or -not $output.Contains($Message, [StringComparison]::Ordinal)) {
    throw "${Name}: expected exit $ExitCode and '$Message', got exit ${actualExitCode}:`n$output"
  }

  if ($ExpectedPath -and -not (Test-Path -LiteralPath $ExpectedPath -PathType Container)) {
    throw "${Name}: expected output at $ExpectedPath."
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

  New-Item -ItemType Directory -Path (Join-Path $fixture 'logs'), $bin -Force | Out-Null
  Copy-Item -LiteralPath (Join-Path $buildOutput 'bin\RunTests') -Destination $bin -Recurse
  Test-Runner 'successful full build' 0 'Usage: RunTests'

  $conflictingConfiguration = if ($Configuration -eq 'Debug') { 'Release' } else { 'Debug' }
  $missingArtifacts = Join-Path $fixture 'missing-artifacts'
  $missingDotNet = Join-Path $fixture 'missing-dotnet.exe'
  $expectedResultsDirectory = Join-Path $fixture "TestResults\$Configuration"
  Test-Runner 'forwarded arguments cannot override validated outputs after --' -1 'Did not find any test assemblies' `
    @('--', "--artifactspath=$missingArtifacts", "--testConfiguration=$conflictingConfiguration", "--dotnet=$missingDotNet", '--include=^$') `
    $expectedResultsDirectory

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
  if (Test-Path -LiteralPath $bin) {
    Remove-Item -LiteralPath $bin -Recurse -Force
  }
  foreach ($path in @($fixture, $prepareOutput)) {
    if (Test-Path -LiteralPath $path) {
      Remove-Item -LiteralPath $path -Recurse -Force
    }
  }
}

exit 0

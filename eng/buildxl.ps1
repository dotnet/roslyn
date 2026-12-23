#Requires -Version 7.0

<#
.SYNOPSIS
Builds Roslyn with BuildXL's native MSBuild resolver.

.DESCRIPTION
Restores the requested project or solution with the SDK pinned by global.json, then lets BuildXL schedule its
MSBuild project graph in a sandbox with an action cache. Outputs use the regular artifacts layout below
artifacts\buildxl (or artifacts\buildxl-runs\<OutputId>), so they never mix with eng\build.ps1 outputs and
eng\buildxl\run-unit-tests.ps1 can run RunTests against them. Pass -Engine MSBuild to build the same graph with the
same properties using plain MSBuild for comparison.
#>

[CmdletBinding(PositionalBinding = $false)]
param(
  [string] $Project = 'Roslyn.slnx',
  [ValidateSet('Debug', 'Release')]
  [Alias('c')]
  [string] $Configuration = 'Debug',
  [ValidateSet('BuildXL', 'MSBuild')]
  [string] $Engine = 'BuildXL',
  [ValidatePattern('^$|^[a-z0-9][a-z0-9-]{0,80}$')]
  [string] $OutputId = '',
  [ValidateRange(1, 128)]
  [int] $Jobs = [Math]::Min(128, [Environment]::ProcessorCount),
  [switch] $WarnAsError,
  [switch] $CI,
  [switch] $PrepareOnly,
  [switch] $SkipRestore,
  [switch] $NoJournal
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version 2.0

function Get-BuildXLFileSystemMode([string[]] $Paths, [switch] $NoJournal) {
  if ($NoJournal) {
    Write-Host 'BuildXL filesystem mode: full input hashing without hardlinks (-NoJournal).'
    return 'FullHashing'
  }

  $volumes = @($Paths | Where-Object { $_ } | ForEach-Object { [IO.Path]::GetPathRoot($_) } | Sort-Object -Unique)
  foreach ($volume in $volumes) {
    $diagnostics = & fsutil.exe usn queryjournal $volume 2>&1
    $code = $LASTEXITCODE
    if ($code -ne 0) {
      Write-Host "BuildXL filesystem mode: full input hashing without hardlinks; journal unavailable on $volume (exit $code): $($diagnostics -join ' ')"
      return 'FullHashing'
    }
  }

  Write-Host 'BuildXL filesystem mode: journal-backed input tracking and hardlinks.'
  return 'Journal'
}

function Initialize-VisualStudioTelemetryMacCache([string] $KeyName = 'Software\Microsoft\VisualStudio\Telemetry\PersistentPropertyBag') {
  # Tasks that start Visual Studio telemetry launch getmac.exe without waiting when this per-user hash is missing.
  # BuildXL fails a pip whose child process outlives MSBuild, so cache the value Visual Studio telemetry would
  # persist and no tool needs to run getmac inside the sandbox.
  $valueName = 'mac.address'
  try {
    $cached = [Microsoft.Win32.Registry]::GetValue("HKEY_CURRENT_USER\$KeyName", $valueName, $null)
    if ($cached -is [string]) {
      # Mirror Visual Studio telemetry: parseable "d:" values are numbers; other strings need a lowercase hash.
      $number = 0.0
      $isNumber = $cached.StartsWith('d:', [StringComparison]::Ordinal) -and [double]::TryParse($cached.Substring(2), [ref] $number)
      if (-not $isNumber -and $cached -cmatch '[a-f0-9]{64}') {
        return
      }
    }

    $output = @(& getmac.exe) -join "`n"
    $code = $LASTEXITCODE
    $mac = $null
    if ($code -eq 0) {
      $mac = [regex]::Matches($output, '(?:[a-z0-9]{2}[:\-]){5}[a-z0-9]{2}', 'IgnoreCase') |
        Where-Object { $_.Value -notmatch '(?:00[:\-]){5}00' } |
        Select-Object -First 1
    }

    if ($null -eq $mac) {
      Write-Host "Visual Studio telemetry MAC hash not cached: getmac exited $code without a usable address."
      return
    }

    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($mac.Value))).ToLowerInvariant()
    $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey($KeyName)
    try {
      $key.SetValue($valueName, "s:$hash", [Microsoft.Win32.RegistryValueKind]::String)
    }
    finally {
      $key.Dispose()
    }

    Write-Host 'Cached the Visual Studio telemetry MAC hash before starting BuildXL.'
  }
  catch {
    Write-Host "Visual Studio telemetry MAC hash not cached: $($_.Exception.Message)"
  }
}

if ($env:OS -ne 'Windows_NT' -or $env:PROCESSOR_ARCHITECTURE -ne 'AMD64') {
  throw 'The BuildXL build requires Windows x64 and PowerShell 7.'
}

$repo = Split-Path $PSScriptRoot -Parent
$projectPath = [IO.Path]::GetFullPath((Join-Path $repo $Project))
$relativeProject = [IO.Path]::GetRelativePath($repo, $projectPath)
if ($relativeProject.StartsWith('..', [StringComparison]::Ordinal) -or
  [IO.Path]::GetExtension($projectPath) -notin @('.csproj', '.vbproj', '.sln', '.slnx', '.slnf') -or
  -not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
  throw 'Project must name an existing MSBuild project or solution inside this checkout.'
}

# This is the public LKG pinned by BuildXL's BuildXLLkgVersionPublic.cmd.
$version = '0.1.0-20261030.6'
$packageHash = '460832AD3CB34CB9D6B7DF3B5CF6059E172045206C48E6D48B9A3A401B0C5802'
$tools = Join-Path $repo "artifacts\buildxl-tools\$version"
$package = Join-Path $tools "microsoft.buildxl.win-x64.$version.nupkg"
$deployment = Join-Path $tools 'deployment'
$bxl = Join-Path $deployment 'bxl.exe'
New-Item -ItemType Directory -Path $tools -Force | Out-Null

if (-not (Test-Path -LiteralPath $package -PathType Leaf)) {
  $download = "$package.$([Guid]::NewGuid().ToString('N')).download"
  try {
    $feed = Invoke-RestMethod 'https://pkgs.dev.azure.com/mseng/PipelineTools/_packaging/BuildXL.External/nuget/v3/index.json'
    $base = @($feed.resources | Where-Object { $_.'@type' -eq 'PackageBaseAddress/3.0.0' })
    if ($base.Count -ne 1) {
      throw 'The BuildXL feed must expose exactly one NuGet package base address.'
    }

    $uri = "$($base[0].'@id')microsoft.buildxl.win-x64/$version/microsoft.buildxl.win-x64.$version.nupkg"
    Write-Host "Downloading BuildXL $version."
    Invoke-WebRequest $uri -OutFile $download
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $packageHash) {
      throw 'Downloaded BuildXL package failed SHA-256 verification.'
    }

    Move-Item -LiteralPath $download -Destination $package
  }
  finally {
    if (Test-Path -LiteralPath $download) {
      Remove-Item -LiteralPath $download
    }
  }
}

if ((Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash -ne $packageHash) {
  throw "BuildXL package failed SHA-256 verification: $package"
}

if (-not (Test-Path -LiteralPath $bxl -PathType Leaf)) {
  $staging = Join-Path $tools "deployment-$([Guid]::NewGuid().ToString('N'))"
  try {
    [IO.Compression.ZipFile]::ExtractToDirectory($package, $staging)
    if (-not (Test-Path -LiteralPath (Join-Path $staging 'bxl.exe') -PathType Leaf)) {
      throw 'The BuildXL package does not contain bxl.exe.'
    }

    [IO.Directory]::Move($staging, $deployment)
  }
  finally {
    if (Test-Path -LiteralPath $staging) {
      Remove-Item -LiteralPath $staging -Recurse -Force
    }
  }
}

$environmentNames = @(
  'PATH', 'DOTNET_INSTALL_DIR', 'DOTNET_NOLOGO', 'NUGET_PACKAGES', 'MSBUILDDEBUGPATH',
  'DOTNET_ROOT', 'DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR', 'DOTNET_MULTILEVEL_LOOKUP', 'DOTNET_CLI_TELEMETRY_OPTOUT',
  'ROSLYN_BUILDXL_ROOT', 'ROSLYN_BUILDXL_PROJECT', 'ROSLYN_BUILDXL_MSBUILD', 'ROSLYN_BUILDXL_PROPERTIES'
)
$originalEnvironment = @{}
foreach ($name in $environmentNames) {
  $originalEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
}

$cachedSdk = Get-Variable -Name _DotNetInstallDir -Scope Global -ErrorAction SilentlyContinue
$cachedSdkValue = if ($null -ne $cachedSdk) { $cachedSdk.Value } else { $null }
try {
  Remove-Variable -Name _DotNetInstallDir -Scope Global -ErrorAction SilentlyContinue
  . (Join-Path $PSScriptRoot 'common\tools.ps1')
  $sdk = InitializeDotNetCli -install:$true -createSdkLocationFile:$false
  $dotnet = Join-Path $sdk 'dotnet.exe'
  $sdkVersion = & $dotnet --version
  if ($LASTEXITCODE -ne 0 -or $sdkVersion -ne $GlobalJson.tools.dotnet) {
    throw 'BuildXL must use the exact SDK pinned by global.json.'
  }

  # Tests can target an older runtime than the SDK; do not silently roll them forward to the SDK's runtime.
  if ($GlobalJson.tools.PSObject.Properties['runtimes']) {
    foreach ($runtime in $GlobalJson.tools.runtimes.PSObject.Properties) {
      foreach ($runtimeVersion in $runtime.Value) {
        # The Arcade helper exits its script when the runtime is already installed.
        & (Join-Path $PSHOME 'pwsh.exe') -NoProfile -File (Join-Path $PSScriptRoot 'common\dotnet-install.ps1') `
          -dotnetPath $sdk -version $runtimeVersion -runtime $runtime.Name
        if ($LASTEXITCODE -ne 0) {
          throw "Failed to install the pinned $($runtime.Name) runtime $runtimeVersion."
        }
      }
    }
  }

  if (-not $env:NUGET_PACKAGES) {
    # BuildXL mounts the package folder read-only, so it must be known before the build starts.
    $env:NUGET_PACKAGES = Join-Path $env:USERPROFILE '.nuget\packages'
  }

  $output = if ($OutputId) { Join-Path $repo "artifacts\buildxl-runs\$OutputId" } else { Join-Path $repo 'artifacts\buildxl' }
  $logs = Join-Path $output 'logs'
  New-Item -ItemType Directory -Path $logs -Force | Out-Null

  # Mirror the properties the Windows CI build legs pass to eng\build.ps1. ArtifactsDir moves bin, obj, log, tmp
  # and packages below the BuildXL output so both build engines can share a checkout.
  $properties = [ordered]@{
    Configuration = $Configuration
    ArtifactsDir = "$output\"
    ContinuousIntegrationBuild = if ($CI) { 'true' } else { 'false' }
    TreatWarningsAsErrors = if ($WarnAsError) { 'true' } else { 'false' }
    UsingToolVSSDK = 'false'
    DeployExtension = 'false'
    GenerateSatelliteAssemblies = 'false'
    PublishReadyToRun = 'false'
    # BuildXL omits CurrentSolutionConfigurationContents from project command lines.
    ShouldUnsetParentConfigurationAndPlatform = 'false'
    # The SDK's IDE project-data cache writes outside the checkout.
    EnableProjectDataOnBuild = 'false'
    UseSharedCompilation = 'true'
    # Never rewrite checked-in XLF files from a sandboxed build.
    UpdateXlfOnBuild = 'false'
    # Static-graph fixes that MSBuild otherwise applies at execution time.
    BeforeMicrosoftNETSdkTargets = Join-Path $PSScriptRoot 'buildxl\msbuild.targets'
  }
  if ($CI) {
    # Matches -skipDocumentation in the Windows CI build legs.
    $properties.GenerateDocumentationFile = 'false'
  }
  foreach ($property in $properties.GetEnumerator()) {
    if ("$($property.Key)$($property.Value)" -match '[=|]') {
      throw "BuildXL global property '$($property.Key)' must not contain '=' or '|'."
    }
  }

  $msbuildProperties = @($properties.GetEnumerator() | ForEach-Object { "/p:$($_.Key)=$($_.Value)" })

  $env:DOTNET_ROOT = $sdk
  $env:DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR = $sdk
  $env:DOTNET_MULTILEVEL_LOOKUP = '0'
  $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
  $env:ROSLYN_BUILDXL_ROOT = $repo
  $env:ROSLYN_BUILDXL_PROJECT = $relativeProject
  $env:ROSLYN_BUILDXL_MSBUILD = Join-Path $sdk "sdk\$sdkVersion"
  $env:ROSLYN_BUILDXL_PROPERTIES = @($properties.GetEnumerator() | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join '|'

  $revision = & git -C $repo rev-parse HEAD
  if ($LASTEXITCODE -ne 0) {
    throw 'Cannot identify the BuildXL source revision.'
  }

  $fileSystemMode = Get-BuildXLFileSystemMode -Paths @($repo, $sdk, $env:NUGET_PACKAGES, $output) -NoJournal:$NoJournal
  [ordered]@{
    SourceRevision = $revision.Trim()
    Sdk = $sdkVersion
    BuildXL = $version
    BuildXLPackageSha256 = $packageHash
    Engine = $Engine
    DotNetRoot = $sdk
    Project = $relativeProject
    Configuration = $Configuration
    Properties = $properties
    Jobs = $Jobs
    ProcessorCount = [Environment]::ProcessorCount
    MSBuildPath = Join-Path $env:ROSLYN_BUILDXL_MSBUILD 'MSBuild.dll'
    FileSystemMode = $fileSystemMode
    NoJournalRequested = $NoJournal.IsPresent
  } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'toolchain.json') -Encoding utf8

  # Wall-clock phase timings so restore and build can be compared across engines. The file is written in the
  # finally block because every path below calls exit.
  $phaseTimingsPath = Join-Path $logs 'phase-timings.json'
  Remove-Item -LiteralPath $phaseTimingsPath -Force -ErrorAction SilentlyContinue
  $phases = [ordered]@{
    SchemaVersion = 1
    Engine = $Engine
    Configuration = $Configuration
    RestoreSeconds = $null
    RestoreExitCode = $null
    BuildSeconds = $null
    BuildExitCode = $null
  }

  Push-Location $repo
  try {
    if (-not $SkipRestore) {
      $phaseWatch = [Diagnostics.Stopwatch]::StartNew()
      & $dotnet msbuild $projectPath /t:Restore @msbuildProperties "/m:$Jobs" /nr:false /nologo /v:minimal "/bl:$logs\restore.binlog"
      $phases.RestoreExitCode = $LASTEXITCODE
      $phases.RestoreSeconds = [math]::Round($phaseWatch.Elapsed.TotalSeconds, 3)
      if ($LASTEXITCODE -ne 0) {
        exit $LASTEXITCODE
      }
    }

    if ($PrepareOnly) {
      exit 0
    }

    if ($Engine -eq 'MSBuild') {
      $phaseWatch = [Diagnostics.Stopwatch]::StartNew()
      & $dotnet msbuild $projectPath /t:Build @msbuildProperties "/m:$Jobs" /nr:false /nologo /v:minimal "/bl:$logs\build.binlog"
      $phases.BuildExitCode = $LASTEXITCODE
      $phases.BuildSeconds = [math]::Round($phaseWatch.Elapsed.TotalSeconds, 3)
      exit $LASTEXITCODE
    }

    $config = Join-Path $output 'config.dsc'
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'buildxl\config.dsc') -Destination $config -Force
    $journalArguments = @()
    if ($fileSystemMode -eq 'FullHashing') {
      # Rehash inputs instead of relying on journal-backed file identities.
      $journalArguments = @('/verifyJournalForEngineVolumes-', '/scanChangeJournal-', '/useFileContentTable-', '/useHardlinks-')
    }

    # BuildXL creates the Azure summary with CreateNew, including when a task retries.
    $summary = Join-Path $logs 'BuildXL.Summary.md'
    if (Test-Path -LiteralPath $summary -PathType Leaf) {
      $history = Join-Path $logs 'summary-history'
      New-Item -ItemType Directory -Path $history -Force | Out-Null
      Move-Item -LiteralPath $summary -Destination (Join-Path $history "BuildXL.Summary.$([Guid]::NewGuid().ToString('N')).md")
    }

    Initialize-VisualStudioTelemetryMacCache
    Write-Host "BuildXL: $relativeProject ($Configuration). Outputs: $output"
    $phaseWatch = [Diagnostics.Stopwatch]::StartNew()
    & $bxl "/config:$config" "/objectDirectory:$output\engine" `
      "/cacheDirectory:$output\cache" "/logsDirectory:$logs" "/maxProc:$Jobs" /server- /remoteTelemetry- /trackBuildsInUserFolder- @journalArguments
    $phases.BuildExitCode = $LASTEXITCODE
    $phases.BuildSeconds = [math]::Round($phaseWatch.Elapsed.TotalSeconds, 3)
    exit $LASTEXITCODE
  }
  finally {
    Pop-Location
    $phases | ConvertTo-Json | Set-Content -LiteralPath $phaseTimingsPath -Encoding utf8
  }
}
finally {
  foreach ($name in $environmentNames) {
    # An untyped null is converted to an empty string by PowerShell's method binder.
    $value = if ($null -eq $originalEnvironment[$name]) { [NullString]::Value } else { $originalEnvironment[$name] }
    [Environment]::SetEnvironmentVariable($name, $value)
  }

  if ($cachedSdk) {
    Set-Variable -Name _DotNetInstallDir -Scope Global -Value $cachedSdkValue
  }
  else {
    Remove-Variable -Name _DotNetInstallDir -Scope Global -ErrorAction SilentlyContinue
  }
}

param (
  [Parameter(Mandatory = $true)][string]$filePath,
  [string]$msbuildEngine = "vs",
  [string]$framework = $null,
  [string]$filter = "" # xUnit query passed to --filter-query
)

Set-StrictMode -version 3.0
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "../eng/build-utils.ps1")

# Run a build
& (Join-Path $PSScriptRoot "./vscode-build.ps1") -filePath $filePath -framework $framework -msbuildEngine $msbuildEngine
if ($LASTEXITCODE -ne 0) {
  exit $LASTEXITCODE
}
Write-Output ""

$fileInfo = Get-ItemProperty $filePath
$projectFileInfo = Get-ProjectFile $fileInfo
if ($projectFileInfo) {
  $dotnetPath = Resolve-Path (Ensure-DotNetSdk) -Relative
  $logFilePrefix = if ($filter) { $fileInfo.Name } else { $projectFileInfo.Name }

  $resultsPath = Join-Path $PSScriptRoot ".." "artifacts/TestResults"
  $resultsPath = Resolve-Path (New-Item -ItemType Directory -Force -Path $resultsPath) -Relative

  # Remove old run logs with the same prefix
  Remove-Item (Join-Path $resultsPath "$logFilePrefix*.html") -ErrorAction SilentlyContinue

  # A fixed report name would be overwritten by each target framework of a multi-targeted project.
  $htmlReportFileName = if ($framework) { "$logFilePrefix.$framework.html" } else { $null }
  $testArgs = @("test", "--project", $projectFileInfo.FullName, "--no-build",
    "--report-xunit-html", "--results-directory", $resultsPath)
  if ($htmlReportFileName) {
    $testArgs += @("--report-xunit-html-filename", $htmlReportFileName)
  }
  if ($filter) {
    $testArgs += @("--filter-query", $filter)
  }
  if ($framework) {
    $testArgs += @("--framework", $framework)
  }

  Write-Output "> $dotnetPath $testArgs"
  & $dotnetPath @testArgs
  exit $LASTEXITCODE
}
else {
  Write-Host "Failed to run tests. $fileInfo is not part of a C# project."

  exit 1
}

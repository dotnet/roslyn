param (
  [Parameter(Mandatory = $true)][string]$filePath,
  [string]$framework = ""
)

Set-StrictMode -version 3.0
$ErrorActionPreference = "Stop"

. (Join-Path $PSScriptRoot "../eng/build-utils.ps1")

$fileInfo = Get-ItemProperty $filePath
$projectFileInfo = Get-ProjectFile $fileInfo
if ($projectFileInfo) {
  $buildArgs = @("build", $projectFileInfo.FullName, "--no-restore", "-v:m", "-tl:off", "-p:RunAnalyzersDuringBuild=false", "-p:GenerateFullPaths=true")
  if ($framework -ne "") {
    $buildArgs += @("--framework", $framework)
  }

  & (Ensure-DotnetSdk) @buildArgs
  exit $LASTEXITCODE
}
else {
  Write-Host "Failed to build project. $fileInfo is not part of a C# / VB project."
  exit 1
}

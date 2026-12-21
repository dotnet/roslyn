param(
    [Parameter(Mandatory = $true)][string] $WorkerScript,
    [Parameter(Mandatory = $true)][string] $CommandsFile,
    [Parameter(Mandatory = $true)][string] $OutputDirectory,
    [Parameter(Mandatory = $true)][string] $EvidenceFile
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($PSVersionTable.PSEdition -ne 'Desktop') {
    & "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -File $PSCommandPath `
        -WorkerScript $WorkerScript -CommandsFile $CommandsFile -OutputDirectory $OutputDirectory -EvidenceFile $EvidenceFile
    exit $LASTEXITCODE
}
$hostPath = $OutputDirectory + '.host.exe'
if (Test-Path -LiteralPath $hostPath) { throw 'Evidence collection requires a new host executable.' }
Add-Type -TypeDefinition ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'VssdkCaptureHost.cs.txt'))) `
    -ReferencedAssemblies ([Management.Automation.PowerShell].Assembly.Location) `
    -OutputAssembly $hostPath -OutputType ConsoleApplication
& $hostPath $WorkerScript $CommandsFile $OutputDirectory $EvidenceFile
exit $LASTEXITCODE

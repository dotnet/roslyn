[CmdletBinding()]
param([string] $Configuration = 'Release')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$snapshot = Join-Path $PSScriptRoot 'version-stamping\ArcadeSigner'
$pin = Get-Content -LiteralPath (Join-Path $snapshot 'candidate.json') -Raw | ConvertFrom-Json
$work = Join-Path $repo 'artifacts\tmp\versionstamp\experimental-signer'
$evidence = Join-Path $repo "artifacts\log\$Configuration\VersionStamp"
$dotnet = Join-Path $repo '.dotnet\dotnet.exe'
if (Test-Path -LiteralPath $work) { throw 'The private signer build directory already exists.' }
[void][IO.Directory]::CreateDirectory($work)
[void][IO.Directory]::CreateDirectory($evidence)
$expected = @($pin.files | ForEach-Object name | Sort-Object)
$actual = @(Get-ChildItem -LiteralPath $snapshot -File -Force | Where-Object Name -NE candidate.json | ForEach-Object Name | Sort-Object)
if (($expected -join "`n") -cne ($actual -join "`n")) { throw 'Private signer source file set differs from its pin.' }
foreach ($file in $pin.files) {
    if ([IO.Path]::GetFileName($file.name) -cne $file.name -or
        (Get-FileHash -LiteralPath (Join-Path $snapshot $file.name) -Algorithm SHA256).Hash -cne $file.sha256) {
        throw "Private signer source changed: $($file.name)"
    }
}
function Invoke-Logged([string] $Name, [string] $Executable, [string[]] $Arguments) {
    $log = Join-Path $evidence "private-signer-$Name.log"
    & $Executable @Arguments *> $log
    $code = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 10 | Write-Host
    if ($code -ne 0) { throw "Private signer $Name failed with $code. See $log" }
}
$source = Join-Path $work 'source'
Invoke-Logged 'init' git @('init', $source)
Invoke-Logged 'line-endings' git @('-C', $source, 'config', 'core.autocrlf', 'false')
Invoke-Logged 'source-eol' git @('-C', $source, 'config', 'core.eol', 'lf')
Invoke-Logged 'remote' git @('-C', $source, 'remote', 'add', 'origin', [string]$pin.repository)
Invoke-Logged 'fetch' git @('-C', $source, 'fetch', '--depth=1', 'origin', [string]$pin.commit)
Invoke-Logged 'checkout' git @('-C', $source, '-c', 'core.autocrlf=false', 'checkout', '--detach', [string]$pin.commit)
$commit = & git -C $source rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $commit -cne $pin.commit) { throw 'The signer source commit differs from its pin.' }
$zipData = Join-Path $source 'src\Microsoft.DotNet.SignTool\src\ZipData.cs'
if ((Get-FileHash -LiteralPath $zipData -Algorithm SHA256).Hash -cne $pin.baseZipDataSha256) {
    throw 'The signer repack source differs from its pinned base.'
}
$patch = Join-Path $snapshot 'ZipData.patch'
Invoke-Logged 'patch-check' git @('-C', $source, 'apply', '--check', $patch)
Invoke-Logged 'patch' git @('-C', $source, 'apply', $patch)
$helper = Join-Path $source 'src\Microsoft.DotNet.SignTool\src\VsixManifestChecksums.cs'
if (Test-Path -LiteralPath $helper) { throw 'The private signer helper unexpectedly exists in its base.' }
Copy-Item -LiteralPath (Join-Path $snapshot 'VsixManifestChecksums.cs.txt') -Destination $helper
$project = Join-Path $source 'src\Microsoft.DotNet.SignTool\Microsoft.DotNet.SignTool.csproj'
$packages = Join-Path $work 'packages'
# The shadow pipeline's OfficialBuildId variable holds an AzDO build ID, which Arcade would read
# from the environment as a yyyyMMdd.N official build ID; the private signer is not an official build.
Remove-Item -LiteralPath Env:OfficialBuildId -ErrorAction SilentlyContinue
Push-Location -LiteralPath $source
try {
    Invoke-Logged 'pack' $dotnet @('pack', $project, '-c', $Configuration, '-o', $packages,
        "/p:PackageVersion=$($pin.packageVersion)",
        "-bl:$(Join-Path $evidence 'private-signer-pack.binlog')", '-v:minimal')
} finally { Pop-Location }
$package = Join-Path $packages "Microsoft.DotNet.SignTool.$($pin.packageVersion).nupkg"
if (@(Get-ChildItem -LiteralPath $packages -Filter '*.nupkg' -File).Count -ne 1) {
    throw 'The private signer build must produce exactly one package.'
}
$packageHash = (Get-FileHash -LiteralPath $package -Algorithm SHA256).Hash
$output = Join-Path $work 'package'
[IO.Compression.ZipFile]::ExtractToDirectory($package, $output)
$files = [ordered]@{}
$archive = [IO.Compression.ZipFile]::OpenRead($package)
try {
    $specEntry = $archive.GetEntry('Microsoft.DotNet.SignTool.nuspec')
    $reader = [IO.StreamReader]::new($specEntry.Open())
    try { [xml]$spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    if ($spec.package.metadata.id -cne 'Microsoft.DotNet.SignTool' -or
        $spec.package.metadata.version -cne $pin.packageVersion -or
        $spec.package.metadata.repository.commit -cne $pin.commit) {
        throw 'The private signer package identity or base source commit is incorrect.'
    }
    foreach ($entry in $archive.Entries) {
        if ($entry.FullName.EndsWith('/')) { continue }
        $stream = $entry.Open()
        try { $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
        finally { $stream.Dispose() }
        $path = Join-Path $output $entry.FullName.Replace('/', '\')
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -cne $hash) {
            throw "Private signer extraction mismatch: $($entry.FullName)"
        }
        $files[$entry.FullName] = $hash
    }
} finally { $archive.Dispose() }
if (@(Get-ChildItem -LiteralPath $output -File -Recurse -Force).Count -ne $files.Count) {
    throw 'Unexpected files in the private signer extraction.'
}
$assembly = Join-Path $output 'lib\net\Microsoft.DotNet.SignTool.dll'
$probe = Join-Path $work 'probe'
[void][IO.Directory]::CreateDirectory($probe)
[IO.File]::WriteAllText((Join-Path $probe 'probe.ps1'), "Write-Output 'probe'")
Invoke-Logged 'activation' $dotnet @('msbuild', (Join-Path $PSScriptRoot 'version-stamping\Probe-ExperimentalSignTool.proj'),
    '/t:Run', "/p:PrivatePackageRoot=$output", "/p:ProbeRoot=$probe",
    "/p:ExpectedTaskAssembly=$assembly", "/p:MicrosoftDotNetSignToolTaskAssembly=$assembly",
    "-bl:$(Join-Path $evidence 'private-signer-activation.binlog')", '/v:minimal')
$roslynCommit = & git -C $repo rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw 'Cannot record the Roslyn source commit for the private signer.' }
@{
    source = 'private-ci-build'; repository = $pin.repository; baseCommit = $pin.commit
    sourceFiles = $pin.files; sourceZipDataSha256 = (Get-FileHash $zipData -Algorithm SHA256).Hash
    helperSha256 = (Get-FileHash $helper -Algorithm SHA256).Hash; packageVersion = $pin.packageVersion
    packageSha256 = $packageHash; taskAssembly = $assembly
    taskSha256 = (Get-FileHash $assembly -Algorithm SHA256).Hash; verifiedPackageFiles = $files
    activation = 'dry-run-task-loading-only'; roslynCommit = $roslynCommit
} | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $evidence 'private-signer-provenance.json') -Encoding utf8
Write-Host "##vso[task.setvariable variable=VersionStampExperimentalSignToolAssembly]$assembly"
Write-Host "PRIVATE_SIGNER_READY=$assembly"

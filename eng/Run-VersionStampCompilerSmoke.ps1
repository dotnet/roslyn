[CmdletBinding()]
param([string] $Configuration = 'Release')

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnet = Join-Path $repo '.dotnet\dotnet.exe'
$evidence = Join-Path $repo "artifacts\log\$Configuration\VersionStamp"
$scratch = Join-Path $repo 'artifacts\tmp\versionstamp-compiler-smoke'
if (Test-Path -LiteralPath $scratch) {
  throw 'Compiler smoke output already exists.'
}
[void][IO.Directory]::CreateDirectory($scratch)
Push-Location -LiteralPath $repo
try {
  $resolved = & $dotnet msbuild (Join-Path $repo 'src\Compilers\CSharp\csc\AnyCpu\csc.csproj') -nologo `
    -p:TargetFramework=net10.0 -t:ResolveFrameworkReferences -getItem:ResolvedTargetingPack
  if ($LASTEXITCODE -ne 0) {
    throw 'The compiler reference-pack resolution failed.'
  }
} finally {
  Pop-Location
}
$packs = ($resolved -join "`n" | ConvertFrom-Json).Items.ResolvedTargetingPack
$pack = @($packs | Where-Object Identity -EQ 'Microsoft.NETCore.App')
if ($pack.Count -ne 1) {
  throw 'Exactly one .NET runtime targeting pack is required.'
}
$reference = Join-Path $pack[0].Path 'ref\net10.0'
if (!(Test-Path -LiteralPath (Join-Path $reference 'System.Runtime.dll'))) {
  throw "The .NET 10 reference pack is missing: $reference"
}
$source = @{
  csc = 'public static class Program { public static void Main() { System.Console.WriteLine(6 * 7); } }'
  vbc = "Public Module Program`nPublic Sub Main()`nSystem.Console.WriteLine(6 * 7)`nEnd Sub`nEnd Module"
}
$runtime = Join-Path $scratch 'smoke.runtimeconfig.json'
'{"runtimeOptions":{"tfm":"net10.0","framework":{"name":"Microsoft.NETCore.App","version":"10.0.0"}}}' | Set-Content -LiteralPath $runtime
foreach ($compiler in @('csc', 'vbc')) {
  $path = Get-ChildItem -LiteralPath (Join-Path $repo "artifacts\bin\$compiler\$Configuration") -Filter "$compiler.dll" -Recurse -File |
    Where-Object FullName -Match '[\\/]net10\.0[\\/]' | Select-Object -First 1 -ExpandProperty FullName
  if (!$path) {
    throw "The stamped $compiler compiler was not found."
  }
  $extension = if ($compiler -eq 'csc') { 'cs' } else { 'vb' }
  $input = Join-Path $scratch "$compiler.$extension"
  $output = Join-Path $scratch "$compiler-smoke.dll"
  [IO.File]::WriteAllText($input, $source[$compiler])
  $arguments = @($path, '/nologo', '/noconfig', '/nostdlib', '/target:exe', "/out:$output",
    "/reference:$(Join-Path $reference 'System.Runtime.dll')", "/reference:$(Join-Path $reference 'System.Console.dll')")
  if ($compiler -eq 'vbc') {
    $arguments += "/vbruntime:$(Join-Path $reference 'Microsoft.VisualBasic.Core.dll')"
    $arguments += '/define:_MYTYPE="Empty"'
  }
  $arguments += $input
  & $dotnet @arguments *> (Join-Path $evidence "$compiler-smoke.log")
  if ($LASTEXITCODE -ne 0) {
    throw "$compiler failed to compile the smoke program. See $evidence."
  }
  $actual = & $dotnet exec --runtimeconfig $runtime $output 2>&1
  if ($LASTEXITCODE -ne 0 -or ($actual -join "`n").Trim() -ne '42') {
    throw "The $compiler smoke program failed: $actual"
  }
  Write-Host "VERSIONSTAMP_COMPILER_SMOKE=$compiler PASS"
}

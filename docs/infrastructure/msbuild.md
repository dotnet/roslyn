# MSBuild usage

Command-line and CI builds use the .NET SDK selected by [global.json](../../global.json). Use `dotnet build` for individual projects or solutions. The repository build scripts use Arcade's `dotnet msbuild` driver to coordinate restore, build, and packaging.

The build does not require Visual Studio; an installed Visual Studio is needed only as the target of VSIX deployment and to run Visual Studio integration tests. Deploy the VSIXes either by launching the `Roslyn.VisualStudio.Setup` project from Visual Studio or by running `Build.cmd -d` from the command line. VSSDK supports VSIX deployment only from .NET Framework MSBuild, so `Build.cmd -d` builds with the MSBuild of the installed Visual Studio.

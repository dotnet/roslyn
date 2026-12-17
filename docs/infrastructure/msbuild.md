# MSBuild usage

Command-line and CI builds use the .NET SDK selected by [global.json](../../global.json). Use `dotnet build` for individual projects or solutions. The repository build scripts use Arcade's `dotnet msbuild` driver to coordinate restore, build, and packaging.

Building inside Visual Studio uses the IDE's MSBuild. Visual Studio is also needed to deploy extensions to an experimental instance or run Visual Studio integration tests, but it does not select the engine used by the build scripts.

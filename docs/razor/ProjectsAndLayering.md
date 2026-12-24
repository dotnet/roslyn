# Razor project structure

Razor lives under `src/Razor/src` in three main areas: `Shared` contains reusable
utilities, `Compiler` parses and compiles Razor documents, and `Razor` contains
Roslyn workspace and IDE tooling. Each area also contains the tests and supporting
projects for its part of the system.

## High level overview

The diagram shows how hosts consume the product projects, and how those projects
layer on each other. The entry points are on the left; every other flow is a project
reference or shared source import. Node
names drop the `Microsoft.`, `CodeAnalysis.`, and `AspNetCore.Razor.` prefixes. Test,
benchmark, and tool projects are listed below their owning area.

![Layers](./overview.svg)

<details>
Created with https://www.sankeymatic.com/build/

Input:
```
VS [1] VS.RazorExtension
VS DevHub [1] Remote.Razor.CoreComponents
VS.RazorExtension [1] VS.LanguageServices.Razor
VS.RazorExtension [1] ContainedLanguage
VS.RazorExtension [1] Remote.Razor
VS.RazorExtension [1] Workspaces
VS.RazorExtension [1] Compiler
VS.RazorExtension [1] Utilities.Shared
Remote.Razor.CoreComponents [1] Remote.Razor
VS.LanguageServices.Razor [1] CohostingShared
VS.LanguageServices.Razor [1] ContainedLanguage
VS.LanguageServices.Razor [1] Workspaces
Roslyn Language Server [1] VSCode.RazorExtension
VSCode.RazorExtension [1] CohostingShared
VSCode.RazorExtension [1] Remote.Razor
VSCode.RazorExtension [1] Workspaces
VSCode.RazorExtension [1] Compiler
VSCode.RazorExtension [1] Utilities.Shared
dotnet format [1] DotNetFormat
DotNetFormat [1] Formatting
DotNetFormat [1] Workspaces.Shared
DotNetFormat [1] Compiler
DotNetFormat [1] Utilities.Shared
Remote.Razor [1] Formatting
Remote.Razor [1] Workspaces
Remote.Razor [1] Compiler
Remote.Razor [1] Utilities.Shared
Workspaces [1] Workspaces.Shared
Workspaces [1] SharedUtilities
Workspaces [1] Compiler
.NET SDK [1] SourceGenerators.Transport
.NET SDK [1] Razor.Toolset
SourceGenerators.Transport [1] Tooling.Internal
Tooling.Internal [1] Compiler
Razor.Toolset [1] Compiler
Compiler [1] Utilities.Shared
Utilities.Shared [1] SharedUtilities

// Settings
size w 1500
size h 800
layout justifyorigins Y
```
</details>

## Shared

`src/Razor/src/Shared` holds projects used across the compiler and tooling.

| Project | Purpose |
|---|---|
| `Microsoft.AspNetCore.Razor.SharedUtilities` | Shared source files included directly in consuming projects. |
| `Microsoft.AspNetCore.Razor.Utilities.Shared` | Common Razor utility types compiled into an assembly. |
| `Microsoft.AspNetCore.Razor.Test.Common` | Common test fixtures for Razor compiler and tooling tests. |
| `Microsoft.AspNetCore.Razor.Utilities.Shared.UnitTests` | Tests for the shared utility assembly. |

## Compiler

`src/Razor/src/Compiler` contains the Razor language implementation and the projects
that package, support, test, and benchmark it.

| Project | Purpose |
|---|---|
| `Microsoft.CodeAnalysis.Razor.Compiler` | Razor parsing, the project engine, Tag Helper discovery, C# generation, and the Razor source generator. |
| `Microsoft.CodeAnalysis.Razor.Tooling.Internal` | Internal compiler tooling binaries used to package the source generator. |
| `Microsoft.AspNetCore.Mvc.Razor.Extensions.Tooling.Internal` | Internal binaries for the legacy MVC Razor extensions. |
| `RazorSyntaxGenerator` | Internal tool that generates Razor syntax nodes from their definitions. |
| `Microsoft.NET.Sdk.Razor.SourceGenerators.Transport` | Packages the Razor source generator and its dependencies for use by the .NET SDK. |
| `Microsoft.Net.Compilers.Razor.Toolset` | Packages a Razor compiler and source generator for SDK projects that need a different compiler version. |
| `Microsoft.AspNetCore.Razor.Language.UnitTests` | Tests Razor language and compiler behavior. |
| `Microsoft.AspNetCore.Razor.Language.Legacy.UnitTests` | Tests legacy Razor language behavior. |
| `Microsoft.CodeAnalysis.Razor.UnitTests` | Tests Roslyn-specific Razor compiler integration, including Tag Helper discovery. |
| `Microsoft.AspNetCore.Mvc.Razor.Extensions.UnitTests` | Tests the MVC Razor compiler extensions. |
| `Microsoft.AspNetCore.Mvc.Razor.Extensions.Version1_X.UnitTests` | Tests MVC Razor extensions against version 1 compatibility shims. |
| `Microsoft.AspNetCore.Mvc.Razor.Extensions.Version2_X.UnitTests` | Tests MVC Razor extensions against version 2 compatibility shims. |
| `Microsoft.AspNetCore.Razor.Test.MvcShim.Version1_X.Compiler` | Version 1 MVC API shims compiled for the extension tests. |
| `Microsoft.AspNetCore.Razor.Test.MvcShim.Version2_X.Compiler` | Version 2 MVC API shims compiled for the extension tests. |
| `Microsoft.NET.Sdk.Razor.SourceGenerators.UnitTests` | Tests the Razor source generator as an SDK compiler extension. |
| `Microsoft.AspNetCore.Razor.Microbenchmarks.Compiler` | Microbenchmarks for Razor compiler operations. |
| `Microsoft.AspNetCore.Razor.Microbenchmarks.Generator` | Microbenchmarks for Razor source generation. |
| `SampleApp` | Sample project used by the source-generator microbenchmarks. |

## Razor tooling

`src/Razor/src/Razor` contains Roslyn workspace integration, language features,
host-specific integrations, command-line formatting, and their supporting projects.

### Tooling and host projects

| Project | Purpose |
|---|---|
| `Microsoft.CodeAnalysis.Razor.Workspaces` | Workspace and document integration shared by Razor tooling, including document mapping and remote service contracts. |
| `Microsoft.CodeAnalysis.Remote.Razor` | Razor language-feature implementations and document services used by the IDE integrations. |
| `Microsoft.VisualStudio.LanguageServices.Razor` | Visual Studio's Razor language services and cohosted LSP endpoints. |
| `Microsoft.VisualStudio.LanguageServer.ContainedLanguage` | Visual Studio editor and language-server infrastructure for projected Razor documents. |
| `Microsoft.VisualStudioCode.RazorExtension` | Razor's cohosted LSP endpoints and services for Roslyn's language server in VS Code. |
| `Microsoft.CodeAnalysis.Razor.DotNetFormat` | Razor document formatting support for `dotnet format`. |
| `Microsoft.VisualStudio.RazorExtension` | Visual Studio Razor extension package. |
| `Microsoft.VisualStudio.RazorExtension.Dependencies` | Visual Studio extension package for Razor dependencies. |
| `Microsoft.CodeAnalysis.Remote.Razor.CoreComponents.x64` | x64 ServiceHub component package for Visual Studio. |
| `Microsoft.CodeAnalysis.Remote.Razor.CoreComponents.arm64` | arm64 ServiceHub component package for Visual Studio. |
| `RazorDeployment` | Groups Visual Studio Razor packages for local deployment and integration testing. |

### Shared source projects

Shared source projects contribute files directly to consuming projects rather than
producing a separate assembly.

| Project | Purpose |
|---|---|
| `Microsoft.CodeAnalysis.Razor.CohostingShared` | LSP endpoints and support shared by the Visual Studio and VS Code integrations. |
| `Microsoft.CodeAnalysis.Razor.Formatting` | Formatting engine and passes shared by IDE formatting services and `dotnet format`. |
| `Microsoft.CodeAnalysis.Razor.Workspaces.Shared` | Workspace helpers shared by the workspace and command-line formatting projects. |

### Tooling tests and utilities

| Project | Purpose |
|---|---|
| `Microsoft.AspNetCore.Razor.Test.Common.Tooling` | Shared fixtures for Razor tooling tests. |
| `Microsoft.AspNetCore.Razor.Test.Common.Cohosting` | Shared fixtures for cohosted language-server endpoint tests. |
| `Microsoft.CodeAnalysis.Razor.CohostingShared.UnitTests` | Tests shared cohosted LSP endpoints. |
| `Microsoft.CodeAnalysis.Razor.FormattingShared.UnitTests` | Formatting tests shared across the IDE and command-line formatter. |
| `Microsoft.CodeAnalysis.Razor.Workspaces.UnitTests` | Tests Razor workspace integration. |
| `Microsoft.CodeAnalysis.Remote.Razor.UnitTests` | Tests Razor remote language services. |
| `Microsoft.VisualStudio.LanguageServer.ContainedLanguage.UnitTests` | Tests Visual Studio contained-language support. |
| `Microsoft.VisualStudio.LanguageServices.Razor.UnitTests` | Tests Visual Studio Razor language services. |
| `Microsoft.VisualStudioCode.RazorExtension.UnitTests` | Tests the VS Code Razor extension and its language-server integration. |
| `Microsoft.CodeAnalysis.Razor.DotNetFormat.UnitTests` | Tests Razor formatting through the command-line formatter. |
| `Microsoft.VisualStudio.Razor.IntegrationTests` | Tests the Razor experience in Visual Studio. |
| `Microsoft.AspNetCore.Razor.Microbenchmarks` | Microbenchmarks for Razor tooling operations. |
| `ComponentApp` | Component project used by tooling benchmarks. |
| `LargeProject` | Large sample project used by tooling benchmarks. |
| `HtmlCompletionDataGenerator` | Tool for generating Razor HTML completion data. |

## Reading the structure

- The compiler is the foundation: tooling uses it to parse Razor documents and work
  with generated C#.
- Workspaces provides the Roslyn document model that connects Razor files to IDE
  features. Remote.Razor contains the language services built on that model.
- The Visual Studio and VS Code projects adapt Razor features to their respective
  editor and language-server hosts. DotNetFormat provides a separate command-line
  formatting entry point.
- `test`, `tools`, and `perf` folders hold the tests, build-time utilities, and
  benchmarks for the area alongside the projects they support.

## Target frameworks

Lower layers target the broadest set of frameworks because they're loaded by every host.

| Projects | Target frameworks |
|---|---|
| Utilities.Shared, Razor.Workspaces | `net10.0`, `netstandard2.0`, `net472` |
| Razor.Compiler, Remote.Razor | `net10.0`, `netstandard2.0` |
| VSCode.RazorExtension, DotNetFormat, Remote.Razor.CoreComponents | `net10.0` |
| Visual Studio projects (LanguageServices.Razor, ContainedLanguage, RazorExtension, RazorExtension.Dependencies, RazorDeployment) | `net472` |

Compiler and VS Code tests target `net10.0`, and Visual Studio tests target `net472`.
Workspaces and Remote.Razor tests also target `net472` in non-developer builds on Windows.

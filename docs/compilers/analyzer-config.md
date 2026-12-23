Compiler Support for AnalyzerConfig
===================================

AnalyzerConfig is an EditorConfig-superset (https://editorconfig.org/) file
format recognized by the Roslyn command line compiler. The options specified
in analyzer config files are recognized by the compiler in two ways: option
keys following the pattern `dotnet_diagnostic.<diagnostic-id>.severity =
<value>` are parsed and interpreted by the compiler to configure the severity
of compiler diagnostics. `<diagnostic-id>` represents the diagnostic ID
matched by the compiler, case-insensitively, to be configured. `<value>` must
be the name of a member of the
[ReportDiagnostic](../../src/Compilers/Core/Portable/Diagnostic/ReportDiagnostic.cs)
enum, also case-insensitive. These settings are then applied on a
per-SyntaxTree to each of the files whose path matched the AnalyzerConfig
name specification in the compilation.

Any properties which do not have the aforementioned pattern are considered
analyzer options and are placed in a PerTreeOptionsProvider on the
[AnalyzerOptions
type](../../src/Compilers/Core/Portable/DiagnosticAnalyzer/AnalyzerOptions.cs) for
use by analyzers.

AnalyzerConfig files can be passed to the command-line compiler through the
`/analyzerconfig:<file-path>` parameter.

## Global analyzer configs

A config named `.globalconfig`, or containing `is_global = true` before any section header, is a global analyzer config.
Its top-level options apply to all files in the compilation regardless of their location.

Named sections in a global analyzer config identify individual files rather than EditorConfig glob patterns.
A section name can be an absolute path or a path relative to the directory containing the config file.
Relative paths may include `.` and `..` components.
Paths use `/` as the directory separator on all platforms,
and EditorConfig special characters must be escaped with `\` to be treated literally.

For example, in `obj/build.globalconfig`:

```ini
is_global = true

[../Components/Counter.razor]
build_metadata.AdditionalFiles.CustomOption = value
```

The section applies only to `Components/Counter.razor` next to the `obj` directory, not to files with the same name elsewhere.

### Config-relative options

Global analyzer config files can declare config-relative path-valued analyzer options with keys beginning with `config_relative_path.`.
The remainder of the key is the analyzer config option key to provide, and the value is a path relative to the analyzer config file.
For example, `/repo/src/MyProject/obj/project.globalconfig` could contain:

```ini
is_global = true
config_relative_path.build_property.ProjectDir = ../
config_relative_path.build_property.MSBuildProjectDirectory = ..
config_relative_path.build_property.IntermediateOutputPath = ./
config_relative_path.build_property.OutDir = ../bin/Debug/
config_relative_path.build_property.ApplicationManifest = app.manifest
```

This is equivalent to:

```ini
is_global = true
build_property.ProjectDir = /repo/src/MyProject/
build_property.MSBuildProjectDirectory = /repo/src/MyProject
build_property.IntermediateOutputPath = /repo/src/MyProject/obj/
build_property.OutDir = /repo/src/MyProject/bin/Debug/
build_property.ApplicationManifest = /repo/src/MyProject/obj/app.manifest
```

The compiler resolves the path relative to the containing analyzer config file.
It exposes each resolved path under the full option key after the `config_relative_path.` prefix.
A trailing separator in the relative value requests a trailing separator in the resolved value,
which allows the config to describe both directory properties and file properties.
An empty relative value produces an empty option value.

For example, the same global config could also contain:

```ini
[/path/to/file.resx]
config_relative_path.build_metadata.AdditionalFiles.RelativeDir = ../Resources/
```

This is equivalent to:

```ini
[/path/to/file.resx]
build_metadata.AdditionalFiles.RelativeDir = /repo/src/MyProject/Resources/
```

The path is resolved relative to the directory containing the global analyzer config, not relative to `/path/to/file.resx`.

Within the same section, an explicit option with the target key overrides the corresponding config-relative value.
Across global config files, resolved properties are merged with the normal `global_level` precedence rules:
a higher-level value wins, while equal-level values conflict and are omitted.
The `config_relative_path` directives are not exposed to analyzers.

These directives are only interpreted in global analyzer config files.
In a regular `.editorconfig` file, `config_relative_path.*` is treated as an ordinary option key:
the path is not resolved and the prefixed key is exposed to analyzers unchanged.

## MSBuild generation

`GenerateMSBuildEditorConfig` writes `<Project>.GeneratedMSBuildEditorConfig.editorconfig` from `<CompilerVisibleProperty>` and `<CompilerVisibleItemMetadata>` items.
By default (`$(GenerateMSBuildEditorConfigFileUseRelativePaths)` = `true`):

- Named sections for `<CompilerVisibleItemMetadata>` items use paths relative to the generated config file when they share a filesystem root, falling back to full paths otherwise.
- Items marked with `ConfigRelativePath="true"` emit `config_relative_path.build_property.*` or `config_relative_path.build_metadata.*` when their evaluated value is a fully-qualified path on the same root as the generated config file:

```xml
<ItemGroup>
  <CompilerVisibleProperty Include="ProjectDir" ConfigRelativePath="true" />
  <CompilerVisibleItemMetadata Include="AdditionalFiles" MetadataName="RelativeDir" ConfigRelativePath="true" />
</ItemGroup>
```

Setting `<GenerateMSBuildEditorConfigFileUseRelativePaths>false</GenerateMSBuildEditorConfigFileUseRelativePaths>` restores full paths in section headers and `build_property.*` / `build_metadata.*` entries.

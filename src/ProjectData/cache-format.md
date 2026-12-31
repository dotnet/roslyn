# ProjectData cache format

C# Dev Kit and other tools persist project evaluation results in `.lscache` files.
`Microsoft.NET.ProjectData.Tasks` writes them during design-time builds, and
`Microsoft.NET.ProjectData` reads them. The wire tokens and the version header are defined under
`cacheFormat` in
[`project-data-schema.json`](Microsoft.NET.ProjectData.Generators/project-data-schema.json).

## Versioning

The header is `version=<major>[.<minor>]`.

- **Readers** accept any file with the same major and ignore data they don't recognize. A file with a
  different major is a cache miss.
- **Writers** that rewrite a file authored by a newer minor preserve its unknown sections, keys and
  metadata, and keep its newer version stamp (`ForwardCompat`). This stops mixed-version teams from
  churning the file.
- **Bump the minor** for purely additive data that an older reader can ignore and an older writer can
  carry forward unchanged. **Bump the major** for anything else.

Because an older writer preserves unknown data byte for byte, data that is *derived* from sections the
older writer regenerates can become stale under a current version stamp. Such data must be able to
detect that it's stale; see `[frameworkAnalyzerReferences]` below.

## `[frameworkAnalyzerReferences]` (2.4)

`[frameworkPacks]` records framework references by pack name, and the reader expands each pack from its
`FrameworkList.xml`. A pack manifest lists every analyzer in the pack, including source generators the
SDK enables only on opt-in, so the section records the evaluated `Pack/File.dll` analyzers:

```ini
[frameworkAnalyzerReferences]
interceptorsNamespaces=Microsoft.Extensions.Validation.Generated
frameworkPacks=Microsoft.AspNetCore.App.Ref;Microsoft.NETCore.App.Ref
Microsoft.AspNetCore.App.Ref/Microsoft.AspNetCore.App.Analyzers.dll
...
```

The two leading lines fingerprint the inputs the list was derived from. The reader uses the list only
while both still match the slice's `/features:InterceptorsNamespaces` value and `[frameworkPacks]`. A
mismatch means an older writer regenerated those sections and carried the list forward unchanged.

When the list is absent or stale, the reader expands every pack analyzer, except known interceptor
generators whose namespace the compiler wouldn't permit (`FrameworkAnalyzerSelection`). The SDK adds a
generator's namespace to `InterceptorsNamespaces` exactly when it enables that generator.

## `[commandLineArguments]`

Arguments are stored in compiler order, one per line, because order matters: a later switch overrides
an earlier one, and the compiler expands a response file (`@file`) where it appears. A merged
multi-target file therefore writes each slice's complete argument list in that slice and never moves
shared arguments into the leading shared block. Older writers did hoist them; readers still place the
shared block's arguments before each slice's own, so both layouts load.

Response-file arguments keep their `@` prefix and store the path in the same portable form as other
cached paths, without quotes (for example `@<PATH>csc.rsp`).

## Project launch properties (2.6)

`RunCommand`, `RunArguments`, and `RunWorkingDirectory` are optional evaluated MSBuild properties.
Values are percent-encoded as UTF-8 so that command-line quoting, backslashes, and line breaks
round-trip without being interpreted as cache syntax.

- A fully qualified command or working directory uses `path:` followed by the percent-encoded
  portable cache path. Bare commands and relative paths have no `path:` prefix and are not rebased.
- The SDK's `dotnet exec "<TargetPath>"` arguments, with a bare or fully qualified `dotnet` host, use
  `exec "<encoded-portable-path>"` followed by the percent-encoded remainder. The reader rebases only
  the quoted assembly path. All other arguments are stored without path changes, even if they contain
  absolute paths.

## Cleanup at the next major version

Compatibility shims for older same-major writers and caches. A new major makes readers reject every
older cache, so these become dead code. When bumping the major, remove each item, empty this list, and
update `ForwardCompatTests.MajorVersionBump_RequiresNextMajorCleanup`. Code for each item carries a
comment pointing here.

- **`[frameworkAnalyzerReferences]` fingerprint lines and their check**
  (`FrameworkAnalyzerSelection.GetFingerprintLines`, `CacheFileReader.GetCurrentFrameworkAnalyzerAllowList`).
  Make the section required whenever `[frameworkPacks]` is present.
- **Namespace fallback for framework analyzers** (`FrameworkAnalyzerSelection.InterceptorGenerators`,
  `IsPermittedByInterceptorsNamespaces`), which exists only for caches without a trustworthy list.
- **Legacy `hash=` header**, which the reader skips before the version line.
- **`CacheFileReader.HasAuthoritativeProjectReferenceDefaults`**, which distinguishes caches written
  before `ProjectReference` defaults were recorded.

A major bump brings back cache churn between mixed-version writers, so do this cleanup alongside a
major bump that's needed for other reasons rather than as a reason to bump.

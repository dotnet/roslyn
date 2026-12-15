// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Locator;
using Microsoft.CodeAnalysis.LanguageServer.HostWorkspace;
using Roslyn.Test.Utilities;
using Xunit.Abstractions;

namespace Microsoft.CodeAnalysis.LanguageServer.UnitTests;

public sealed class LanguageServerProjectCacheTests(ITestOutputHelper testOutputHelper) : AbstractLanguageServerHostTests(testOutputHelper)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedSdkAnalyzersUseGlobalJson(bool rollForward)
    {
        await using var server = await CreateLanguageServerAsync(serverConfiguration: ServerConfigurationWithoutDevKit);
        var directory = TempRoot.CreateDirectory();
        var sdks = MSBuildLocator.QueryVisualStudioInstances(new VisualStudioInstanceQueryOptions
        {
            DiscoveryTypes = DiscoveryType.DotNetSdk,
            WorkingDirectory = directory.Path,
            AllowAllRuntimeVersions = true,
            AllowAllDotnetLocations = true,
        }).OrderBy(instance => instance.Version).ToArray();
        var sdk = rollForward ? sdks.Last() : sdks.First();

        // MSBuild Locator can return paths with mixed directory separators on Windows.
        var sdkPath = Path.GetFullPath(sdk.MSBuildPath);
        var sdkVersion = Path.GetFileName(Path.TrimEndingDirectorySeparator(sdkPath));
        directory.CreateFile("global.json").WriteAllText($$"""
            {
              "sdk": {
                "version": "{{(rollForward ? $"{sdk.Version.Major}.{sdk.Version.Minor}.0" : sdkVersion)}}",
                "rollForward": "{{(rollForward ? "latestFeature" : "disable")}}",
                "allowPrerelease": true
              }
            }
            """);

        var projectDirectory = directory.CreateDirectory("Nested");
        var projectPath = projectDirectory.CreateFile("Cached.csproj").Path;
        projectDirectory.CreateFile("Cached.csproj.lscache").WriteAllText("""
            version=2

            [project]
            language=C#

            [analyzerReferences]
            <NETSDK>/Sdks/Microsoft.NET.Sdk/analyzers/Microsoft.CodeAnalysis.NetAnalyzers.dll
            """);

        var projectSystem = server.GetRequiredLspService<LanguageServerProjectSystem>();
        var cachedProject = await projectSystem.GetTestAccessor().TryLoadProjectFromCacheAsync(projectPath, CancellationToken.None);
        Assert.NotNull(cachedProject);

        var projectInfo = Assert.Single(cachedProject.Value.Item1);
        Assert.NotNull(projectInfo.AnalyzerReferences);
        var analyzerPath = Assert.Single(projectInfo.AnalyzerReferences);
        Assert.Equal(
            Path.Combine(sdkPath, "Sdks", "Microsoft.NET.Sdk", "analyzers", "Microsoft.CodeAnalysis.NetAnalyzers.dll"),
            analyzerPath);

        // This analyzer is present in all recent SDKs, so asserting the file exists is a good way to assert sdk.MSBuildPath was the
        // right path to pass. If this fails because the analyzer is moved in a newer SDK, we should just update the test accordingly.
        Assert.True(File.Exists(analyzerPath), $"Expected '{analyzerPath}' to exist in the selected SDK.");
    }

    [Fact]
    public async Task CachedProjectLoadsWithoutSdkAnalyzersWhenSdkIsMissing()
    {
        await using var server = await CreateLanguageServerAsync(serverConfiguration: ServerConfigurationWithoutDevKit);
        var directory = TempRoot.CreateDirectory();
        directory.CreateFile("global.json").WriteAllText("""
            {
              "sdk": {
                "version": "4242.0.100",
                "rollForward": "disable"
              }
            }
            """);

        var projectPath = directory.CreateFile("Cached.csproj").Path;
        directory.CreateFile("Cached.csproj.lscache").WriteAllText("""
            version=2

            [project]
            language=C#

            [analyzerReferences]
            <NETSDK>/Sdks/Microsoft.NET.Sdk/analyzers/Microsoft.CodeAnalysis.NetAnalyzers.dll
            """);

        var projectSystem = server.GetRequiredLspService<LanguageServerProjectSystem>();
        var cachedProject = await projectSystem.GetTestAccessor().TryLoadProjectFromCacheAsync(projectPath, CancellationToken.None);
        Assert.NotNull(cachedProject);

        var projectInfo = Assert.Single(cachedProject.Value.Item1);
        Assert.NotNull(projectInfo.AnalyzerReferences);
        Assert.Empty(projectInfo.AnalyzerReferences);
    }

    [Fact, WorkItem("https://github.com/dotnet/vscode-csharp/issues/9885")]
    public async Task CachedDocumentsPreserveFolders()
    {
        await using var server = await CreateLanguageServerAsync(serverConfiguration: ServerConfigurationWithoutDevKit);
        var directory = TempRoot.CreateDirectory();
        var projectPath = directory.CreateFile("Cached.csproj").Path;
        directory.CreateFile("Cached.csproj.lscache").WriteAllText("""
            version=2

            [project]
            language=C#

            [sourceFiles]
            B/C/File.cs
            ../Shared/Linked.cs
             @link=Logical/Folder/Linked.cs
            Root.cs
             @link=

            [additionalFiles]
            Data/Nested/Additional.txt

            [analyzerConfigFiles]
            Config/Nested/.editorconfig
            """);
        var projectSystem = server.GetRequiredLspService<LanguageServerProjectSystem>();
        var cachedProject = await projectSystem.GetTestAccessor().TryLoadProjectFromCacheAsync(projectPath, CancellationToken.None);
        Assert.NotNull(cachedProject);

        var projectInfo = Assert.Single(cachedProject.Value.Item1);
        Assert.Equal(3, projectInfo.Documents.Length);

        var document = projectInfo.Documents.Single(document => Path.GetFileName(document.FilePath) == "File.cs");
        Assert.Equal(Path.Combine(directory.Path, "B", "C", "File.cs"), document.FilePath);
        Assert.Equal(document.FilePath, document.LogicalPath);
        Assert.False(document.IsLinked);
        AssertEx.Equal(["B", "C"], document.Folders);

        var linkedDocument = projectInfo.Documents.Single(document => document.IsLinked);
        Assert.Equal(Path.GetFullPath(Path.Combine(directory.Path, "..", "Shared", "Linked.cs")), linkedDocument.FilePath);
        Assert.Equal("Logical/Folder/Linked.cs", linkedDocument.LogicalPath);
        AssertEx.Equal(["Logical", "Folder"], linkedDocument.Folders);

        var rootDocument = projectInfo.Documents.Single(document => Path.GetFileName(document.FilePath) == "Root.cs");
        Assert.Equal(Path.Combine(directory.Path, "Root.cs"), rootDocument.FilePath);
        Assert.Equal(rootDocument.FilePath, rootDocument.LogicalPath);
        Assert.False(rootDocument.IsLinked);
        Assert.Empty(rootDocument.Folders);

        var additionalDocument = Assert.Single(projectInfo.AdditionalDocuments);
        Assert.Equal(Path.Combine(directory.Path, "Data", "Nested", "Additional.txt"), additionalDocument.FilePath);
        AssertEx.Equal(["Data", "Nested"], additionalDocument.Folders);

        var analyzerConfigDocument = Assert.Single(projectInfo.AnalyzerConfigDocuments);
        Assert.Equal(Path.Combine(directory.Path, "Config", "Nested", ".editorconfig"), analyzerConfigDocument.FilePath);
        AssertEx.Equal(["Config", "Nested"], analyzerConfigDocument.Folders);
    }

    [Fact]
    public async Task CachedReferencesPreserveAliasesAndEmbedInteropTypes()
    {
        await using var server = await CreateLanguageServerAsync(serverConfiguration: ServerConfigurationWithoutDevKit);
        var directory = TempRoot.CreateDirectory();
        var projectPath = directory.CreateFile("Cached.csproj").Path;
        directory.CreateFile("Cached.csproj.lscache").WriteAllText("""
            version=2

            [project]
            language=C#

            [commandLineArguments]
            /target:library

            [analyzerReferences]
            cached analyzer.dll

            ---

            [project]
            language=C#

            [sliceDimensions]
            TargetFramework=net10.0

            [metadataReferences]
            cached reference,interop.dll
             @aliases=global,Interop
             @embedInteropTypes
            regular reference.dll
            """);
        var projectSystem = server.GetRequiredLspService<LanguageServerProjectSystem>();
        var cachedProject = await projectSystem.GetTestAccessor().TryLoadProjectFromCacheAsync(projectPath, CancellationToken.None);
        Assert.NotNull(cachedProject);

        var projectInfo = Assert.Single(cachedProject.Value.Item1);
        Assert.Equal(projectPath, projectInfo.FilePath);
        Assert.Equal(LanguageNames.CSharp, projectInfo.Language);
        AssertEx.Equal(["/target:library"], projectInfo.CommandLineArgs);

        Assert.NotNull(projectInfo.MetadataReferences);
        Assert.Equal(2, projectInfo.MetadataReferences.Length);

        var interopReference = projectInfo.MetadataReferences.Single(reference => reference.EmbedInteropTypes);
        Assert.Equal(Path.Combine(directory.Path, "cached reference,interop.dll"), interopReference.Path);
        AssertEx.Equal(["global", "Interop"], interopReference.Aliases);

        var regularReference = projectInfo.MetadataReferences.Single(reference => !reference.EmbedInteropTypes);
        Assert.Equal(Path.Combine(directory.Path, "regular reference.dll"), regularReference.Path);
        Assert.Empty(regularReference.Aliases);

        Assert.NotNull(projectInfo.AnalyzerReferences);
        Assert.Equal(Path.Combine(directory.Path, "cached analyzer.dll"), Assert.Single(projectInfo.AnalyzerReferences));
    }
}

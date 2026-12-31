// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

extern alias ProjectDataAssembly;

using System.Collections.Immutable;
using Microsoft.Build.Framework;
using Moq;
using Roslyn.Test.Utilities;
using Roslyn.Utilities;
using Xunit;
using ProductDataFromProjectDataAssembly = ProjectDataAssembly::Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks.Tests;

[CollectionDefinition(DotnetRootEnvCollection.Name, DisableParallelization = true)]
public sealed class DotnetRootEnvCollection
{
	public const string Name = "DotnetRootEnv";
}

/// <summary>
/// End-to-end equivalence: a cache file produced by the writer must, when read back through
/// <see cref="CacheFileReader"/>, materialize the same set of metadata and analyzer references
/// the writer was handed. This guards against drift between the new <c>[frameworkPacks]</c>
/// section + reader-side <c>FrameworkList.xml</c> expansion and the old "list every ref-pack
/// DLL inline" approach.
/// </summary>
[Collection(DotnetRootEnvCollection.Name)]
public class LsCacheRoundTripEquivalenceTests
{
	private const string RequestDelegateGenerator = "Microsoft.AspNetCore.Http.RequestDelegateGenerator.dll";
	private const string ConfigurationBindingGenerator = "Microsoft.Extensions.Configuration.Binder.SourceGeneration.dll";

	[Theory]
	// Absent namespace: excluded, both for a legacy cache and for a stale allow-list.
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"", null, false)]
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"", "interceptorsNamespaces=Microsoft.AspNetCore.Http.Generated", false)]
	// Permitted namespace: included, both for a legacy cache and when a stale allow-list omits it.
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Configuration.Binder.SourceGeneration\"", null, true)]
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Configuration.Binder.SourceGeneration\"", "interceptorsNamespaces=", true)]
	public async Task Read_ConfigurationBindingGenerator_FollowsItsInterceptorNamespace(string commandLine, string? staleFingerprint, bool expectGenerator)
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll"], ["Sample.Analyzer.dll", ConfigurationBindingGenerator]);
		string? allowList = staleFingerprint is null
			? null
			: $"{staleFingerprint}\nframeworkPacks=Test.Filtered.App.Ref\nTest.Filtered.App.Ref/Sample.Analyzer.dll";

		var slice = Assert.Single(await ReadAsync(pack, SingleSliceCache(staleFingerprint is null ? "version=2.3" : "version=2.4", commandLine, allowList)));

		Assert.Equal(
			expectGenerator ? [ConfigurationBindingGenerator, "Sample.Analyzer.dll"] : ["Sample.Analyzer.dll"],
			slice.AnalyzerReferences.Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
	}

	[Theory]
	[InlineData("", false)]
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"", false)]
	[InlineData("/features:\"InterceptorsNamespaces=;Microsoft.AspNetCore.Http.Generated\"", true)]
	[InlineData("/features:InterceptorsNamespaces=Microsoft.AspNetCore", true)]
	[InlineData("/features:InterceptorsNamespaces=global", true)]
	[InlineData("/features:InterceptorsNamespaces=Microsoft.AspNetCore.Http.GeneratedCode", false)]
	[InlineData("/features:InterceptorsNamespaces=Microsoft.AspNetCore.Http.Generated\n/features:InterceptorsNamespaces=Other", false)]
	[InlineData("/features:InterceptorsNamespaces=Microsoft.AspNetCore.Http.Generated\n/features", false)]
	[InlineData("/features:InterceptorsNamespaces=Microsoft.AspNetCore.Http.Generated\n/features:InterceptorsNamespaces", false)]
	[InlineData("/features:\"InterceptorsNamespaces=; Microsoft.AspNetCore.Http.Generated\"", false)]
	public async Task Read_LegacyFrameworkPack_EnablesInterceptorGeneratorsOnlyForPermittedNamespaces(string commandLine, bool expectGenerator)
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll"], ["Sample.Analyzer.dll", RequestDelegateGenerator]);

		var slice = Assert.Single(await ReadAsync(pack, SingleSliceCache("version=2.3", commandLine, frameworkAnalyzerReferences: null)));

		Assert.Equal(
			expectGenerator ? [RequestDelegateGenerator, "Sample.Analyzer.dll"] : ["Sample.Analyzer.dll"],
			slice.AnalyzerReferences.Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
	}

	[Theory]
	// Current fingerprint: the exact allow-list wins, even where the namespace would permit the generator.
	[InlineData("interceptorsNamespaces=Microsoft.AspNetCore.Http.Generated\nframeworkPacks=Test.Filtered.App.Ref", false)]
	// Stale fingerprint, as when an older writer regenerated the command line but carried the
	// section forward: the namespace heuristic replaces the allow-list.
	[InlineData("interceptorsNamespaces=\nframeworkPacks=Test.Filtered.App.Ref", true)]
	// Stale pack list.
	[InlineData("interceptorsNamespaces=Microsoft.AspNetCore.Http.Generated\nframeworkPacks=Other.App.Ref", true)]
	// Incomplete or missing fingerprint: never trusted.
	[InlineData("interceptorsNamespaces=Microsoft.AspNetCore.Http.Generated", true)]
	[InlineData(null, true)]
	public async Task Read_FrameworkAnalyzerAllowList_IsTrustedOnlyWhenFingerprintMatches(string? fingerprint, bool expectGenerator)
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll"], ["Sample.Analyzer.dll", RequestDelegateGenerator]);
		string allowList = (fingerprint is null ? "" : fingerprint + "\n") + "Test.Filtered.App.Ref/Sample.Analyzer.dll";

		var slice = Assert.Single(await ReadAsync(pack, SingleSliceCache(
			"version=2.4",
			"/features:\"InterceptorsNamespaces=;Microsoft.AspNetCore.Http.Generated\"",
			allowList)));

		Assert.Equal(expectGenerator, slice.AnalyzerReferences.Any(path => Path.GetFileName(path) == RequestDelegateGenerator));
	}

	[Fact]
	public async Task Read_FrameworkPackAddedByOlderWriter_KeepsTheNewPacksAnalyzers()
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll"], ["Sample.Analyzer.dll", RequestDelegateGenerator]);
		CopyDirectory(
			Path.Combine(pack.DotNetRoot, "packs", "Test.Filtered.App.Ref", "10.0.7"),
			Path.Combine(pack.DotNetRoot, "packs", "Test.Added.App.Ref", "10.0.7"));

		// A 2.4 writer recorded one pack. An older writer then regenerated [frameworkPacks] after a
		// framework reference was added, leaving InterceptorsNamespaces and the allow-list unchanged.
		string content = string.Join("\n",
			"version=2.4",
			"[project]", "project=App.csproj", "language=C#", "primary",
			"[properties]", "TargetFramework=net10.0",
			"[commandLineArguments]", "/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"",
			"[frameworkPacks]", "Test.Added.App.Ref", "Test.Filtered.App.Ref",
			"[frameworkAnalyzerReferences]",
			"interceptorsNamespaces=Microsoft.Extensions.Validation.Generated",
			"frameworkPacks=Test.Filtered.App.Ref",
			"Test.Filtered.App.Ref/Sample.Analyzer.dll",
			"");

		var slice = Assert.Single(await ReadAsync(pack, content));

		// The stale allow-list is ignored, so the added pack keeps its analyzers, while the namespace
		// filter still excludes the generator.
		Assert.Contains(slice.AnalyzerReferences, path => path.Contains("Test.Added.App.Ref") && Path.GetFileName(path) == "Sample.Analyzer.dll");
		Assert.Contains(slice.AnalyzerReferences, path => path.Contains("Test.Filtered.App.Ref") && Path.GetFileName(path) == "Sample.Analyzer.dll");
		Assert.DoesNotContain(slice.AnalyzerReferences, path => Path.GetFileName(path) == RequestDelegateGenerator);
	}

	[Fact]
	public async Task Read_LegacyMultiTarget_ExpandsSharedFrameworkPacksPerTargetFramework()
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll"], ["Sample.Analyzer.dll", RequestDelegateGenerator]);
		CopyDirectory(
			Path.Combine(pack.DotNetRoot, "packs", "Test.Filtered.App.Ref", "10.0.7"),
			Path.Combine(pack.DotNetRoot, "packs", "Test.Filtered.App.Ref", "11.0.1"));

		// Released writers hoist identical [frameworkPacks] into the shared slice, while the
		// command line differs per target framework.
		string content = string.Join("\n",
			"version=2.3",
			"[project]", "project=App.csproj", "language=C#",
			"[commandLineArguments]", "/nullable:enable",
			"[frameworkPacks]", "Test.Filtered.App.Ref",
			"---",
			"[project]", "language=C#", "primary",
			"[sliceDimensions]", "TargetFramework=net10.0",
			"[properties]", "TargetFramework=net10.0",
			"[commandLineArguments]", "/features:\"InterceptorsNamespaces=;Microsoft.Extensions.Validation.Generated\"",
			"---",
			"[project]", "language=C#",
			"[sliceDimensions]", "TargetFramework=net11.0",
			"[properties]", "TargetFramework=net11.0",
			"[commandLineArguments]", "/features:\"InterceptorsNamespaces=;Microsoft.AspNetCore.Http.Generated\"",
			"");

		var slices = await ReadAsync(pack, content);

		var shared = Assert.Single(slices, s => s.SliceDimensions.IsEmpty);
		Assert.Empty(shared.AnalyzerReferences);
		Assert.Empty(shared.MetadataReferences);

		var net10 = Assert.Single(slices, s => s.SliceDimensions.GetValueOrDefault("TargetFramework") == "net10.0");
		Assert.Equal(["Sample.Analyzer.dll"], net10.AnalyzerReferences.Select(Path.GetFileName));
		Assert.All(net10.AnalyzerReferences.Concat(net10.MetadataReferences.Select(r => r.FilePath)), path => Assert.Contains("10.0.7", path));

		var net11 = Assert.Single(slices, s => s.SliceDimensions.GetValueOrDefault("TargetFramework") == "net11.0");
		Assert.Equal([RequestDelegateGenerator, "Sample.Analyzer.dll"], net11.AnalyzerReferences.Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase));
		Assert.All(net11.AnalyzerReferences.Concat(net11.MetadataReferences.Select(r => r.FilePath)), path => Assert.Contains("11.0.1", path));
	}

	[Fact]
	public async Task Read_LegacyMultiTarget_SharedExplicitReferencesStillOverrideFrameworkPackFiles()
	{
		using TempPack pack = TempPack.Create("Test.Filtered.App.Ref", "10.0.7", ["System.Sample.dll", "System.Other.dll"], ["Sample.Analyzer.dll", "Other.Analyzer.dll"]);

		// NuGet packages that replace pack files are explicit shared references, while the packs
		// themselves are now expanded per target framework.
		string content = string.Join("\n",
			"version=2.3",
			"[project]", "project=App.csproj", "language=C#",
			"[metadataReferences]", "nuget/", " System.Sample.dll",
			"[analyzerReferences]", "nuget/", " Sample.Analyzer.dll",
			"[frameworkPacks]", "Test.Filtered.App.Ref",
			"---",
			"[project]", "language=C#", "primary",
			"[sliceDimensions]", "TargetFramework=net10.0",
			"[properties]", "TargetFramework=net10.0",
			"");

		var net10 = Assert.Single(await ReadAsync(pack, content), s => !s.SliceDimensions.IsEmpty);

		Assert.Equal(["System.Other.dll"], net10.MetadataReferences.Select(r => Path.GetFileName(r.FilePath)));
		Assert.Equal(["Other.Analyzer.dll"], net10.AnalyzerReferences.Select(Path.GetFileName));
	}

	[Fact]
	public async Task FullRoundTrip_MultiTarget_HoistedSdkAnalyzerSections_MatchSingleSliceReads()
	{
		string root = Path.Combine(Path.GetTempPath(), "lscache-roundtrip-sdk-" + Guid.NewGuid().ToString("N"));
		try
		{
			string nugetRoot = Path.Combine(root, "nuget");
			string sdkPath = Path.Combine(root, "dotnet", "sdk", "11.0.100");
			string targetsDir = Path.Combine(sdkPath, "Sdks", "Microsoft.NET.Sdk", "targets");
			string analyzerConfigDir = Path.Combine(sdkPath, "Sdks", "Microsoft.NET.Sdk", "analyzers", "build", "config");
			string codeStyleConfigDir = Path.Combine(sdkPath, "Sdks", "Microsoft.NET.Sdk", "codestyle", "cs", "build", "config");
			Directory.CreateDirectory(targetsDir);
			Directory.CreateDirectory(analyzerConfigDir);
			Directory.CreateDirectory(codeStyleConfigDir);

			File.WriteAllText(
				Path.Combine(sdkPath, "Microsoft.NETCoreSdk.BundledVersions.props"),
				"""
				<Project>
				  <ItemGroup>
				    <KnownILLinkPack Include="Microsoft.NET.ILLink.Tasks" TargetFramework="net11.0" ILLinkPackVersion="11.0.2" />
				    <KnownILLinkPack Include="Microsoft.NET.ILLink.Tasks" TargetFramework="net8.0" ILLinkPackVersion="8.0.15" />
				  </ItemGroup>
				</Project>
				""");
			File.WriteAllText(
				Path.Combine(targetsDir, "Microsoft.NET.Sdk.Analyzers.targets"),
				"""
				<Project>
				  <PropertyGroup>
				    <_NoneAnalysisLevel>4.0</_NoneAnalysisLevel>
				    <_LatestAnalysisLevel>11.0</_LatestAnalysisLevel>
				    <_PreviewAnalysisLevel>12.0</_PreviewAnalysisLevel>
				  </PropertyGroup>
				</Project>
				""");
			File.WriteAllText(Path.Combine(analyzerConfigDir, "analysislevel_8_default.globalconfig"), string.Empty);
			File.WriteAllText(Path.Combine(analyzerConfigDir, "analysislevel_11_default.globalconfig"), string.Empty);
			File.WriteAllText(Path.Combine(codeStyleConfigDir, "analysislevelstyle_default.globalconfig"), string.Empty);

			string illink11Dir = Path.Combine(nugetRoot, "microsoft.net.illink.tasks", "11.0.2", "analyzers", "dotnet", "cs");
			string illink8Dir = Path.Combine(nugetRoot, "microsoft.net.illink.tasks", "8.0.15", "analyzers", "dotnet", "cs");
			Directory.CreateDirectory(illink11Dir);
			Directory.CreateDirectory(illink8Dir);
			File.WriteAllText(Path.Combine(illink11Dir, "ILLink11.dll"), string.Empty);
			File.WriteAllText(Path.Combine(illink8Dir, "ILLink8.dll"), string.Empty);

			string slice11Content = string.Join("\n",
				"[project]", "project=App.csproj", "language=C#",
				"[sliceDimensions]", "TargetFramework=net11.0",
				"[properties]", "TargetFramework=net11.0",
				"[sdkAnalyzerPacks]", "Microsoft.NET.ILLink.Tasks",
				"[sdkAnalyzerConfigPolicy]", "Microsoft.NET.Sdk/analyzers", "Microsoft.NET.Sdk/codestyle/cs",
				"");
			string slice8Content = string.Join("\n",
				"[project]", "project=App.csproj", "language=C#",
				"[sliceDimensions]", "TargetFramework=net8.0",
				"[properties]", "TargetFramework=net8.0",
				"[sdkAnalyzerPacks]", "Microsoft.NET.ILLink.Tasks",
				"[sdkAnalyzerConfigPolicy]", "Microsoft.NET.Sdk/analyzers", "Microsoft.NET.Sdk/codestyle/cs",
				"");

			List<ProjectDataMerger.SliceData> parsedSlices =
			[
				ProjectDataMerger.ParseSlice(slice11Content),
				ProjectDataMerger.ParseSlice(slice8Content),
			];
			using StringWriter mergedWriter = new();
			ProjectDataMerger.WriteMergedContent(mergedWriter, parsedSlices, targetFrameworks: "net11.0;net8.0");
			string mergedContent = mergedWriter.ToString();

			// Merger hoists identical SDK analyzer sections into the shared block.
			int firstSep = mergedContent.IndexOf(CacheFormat.SliceSeparator, StringComparison.Ordinal);
			Assert.True(firstSep > 0);
			string sharedPart = mergedContent.Substring(0, firstSep);
			Assert.Contains("[sdkAnalyzerPacks]", sharedPart);
			Assert.Contains("[sdkAnalyzerConfigPolicy]", sharedPart);

			string projectFile = Path.Combine(root, "App.csproj");
			ProductDataFromProjectDataAssembly.CachePathResolver resolver = new(
				sdkVersion: "11.0.100", sdkPath: sdkPath, dotnetRoots: [], nugetFolders: [nugetRoot], netFxRefRoot: null);

			async Task<ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData>> ReadContentAsync(string text)
			{
				using StringReader reader = new(text);
				return await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
					reader, resolver, root, projectFile, expectedProjectFilePath: null,
					stringPool: null, cancellationToken: TestContext.Current.CancellationToken);
			}

			var mergedSlices = await ReadContentAsync(mergedContent);
			var single11 = Assert.Single(await ReadContentAsync("version=2.4\n\n" + slice11Content));
			var single8 = Assert.Single(await ReadContentAsync("version=2.4\n\n" + slice8Content));

			var shared = Assert.Single(mergedSlices, s => s.SliceDimensions.IsEmpty);
			Assert.Empty(shared.AnalyzerReferences);
			Assert.Empty(shared.AnalyzerConfigFiles);

			var merged11 = Assert.Single(mergedSlices, s => s.SliceDimensions.GetValueOrDefault("TargetFramework") == "net11.0");
			Assert.Equal<string>(single11.AnalyzerReferences, merged11.AnalyzerReferences);
			Assert.Equal<string>(single11.AnalyzerConfigFiles, merged11.AnalyzerConfigFiles);
			Assert.Equal(["ILLink11.dll"], merged11.AnalyzerReferences.Select(Path.GetFileName));
			Assert.Equal(2, merged11.AnalyzerConfigFiles.Length);

			var merged8 = Assert.Single(mergedSlices, s => s.SliceDimensions.GetValueOrDefault("TargetFramework") == "net8.0");
			Assert.Equal<string>(single8.AnalyzerReferences, merged8.AnalyzerReferences);
			Assert.Equal<string>(single8.AnalyzerConfigFiles, merged8.AnalyzerConfigFiles);
			Assert.Equal(["ILLink8.dll"], merged8.AnalyzerReferences.Select(Path.GetFileName));
			Assert.Single(merged8.AnalyzerConfigFiles);
		}
		finally
		{
			try { Directory.Delete(root, recursive: true); } catch { }
		}
	}

	private static string SingleSliceCache(string version, string commandLine, string? frameworkAnalyzerReferences)
		=> string.Join("\n",
			version,
			"[project]", "project=App.csproj", "language=C#", "primary",
			"[properties]", "TargetFramework=net10.0",
			"[commandLineArguments]", commandLine,
			"[frameworkPacks]", "Test.Filtered.App.Ref",
			frameworkAnalyzerReferences is null ? "" : "[frameworkAnalyzerReferences]\n" + frameworkAnalyzerReferences,
			"");

	private static async Task<ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData>> ReadAsync(TempPack pack, string content)
	{
		ProductDataFromProjectDataAssembly.CachePathResolver resolver = new(
			sdkVersion: null, sdkPath: null, dotnetRoots: [pack.DotNetRoot], nugetFolders: [], netFxRefRoot: null);
		using StringReader reader = new(content);
		return await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
			reader, resolver, pack.Root, Path.Combine(pack.Root, "App.csproj"), expectedProjectFilePath: null,
			stringPool: null, cancellationToken: TestContext.Current.CancellationToken);
	}

	private static void CopyDirectory(string source, string destination)
	{
		foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
		{
			string target = Path.Combine(destination, Path.GetRelativePath(source, file));
			Directory.CreateDirectory(Path.GetDirectoryName(target)!);
			File.Copy(file, target);
		}
	}
	[Theory]
	[InlineData(0)]
	[InlineData(1)]
	[InlineData(2)]
	public async Task FullRoundTrip_FrameworkPack_DoesNotEnableExcludedGenerators(int analyzerCount)
	{
		using TempPack pack = TempPack.Create(
			packName: "Test.Filtered.App.Ref",
			packVersion: "10.0.7",
			managed: ["System.Sample.dll"],
			analyzers: ["Sample.Analyzer.dll", "Microsoft.AspNetCore.Http.RequestDelegateGenerator.dll"]);
		string projectFile = Path.Combine(pack.Root, "App.csproj");
		string packRoot = Path.Combine(pack.DotNetRoot, "packs", "Test.Filtered.App.Ref", "10.0.7");
		ITaskItem[] availableAnalyzers =
			[MakeItem(Path.Combine(packRoot, "analyzers", "dotnet", "cs", "Sample.Analyzer.dll")),
				MakeItem(Path.Combine(packRoot, "analyzers", "dotnet", "cs", "Microsoft.AspNetCore.Http.RequestDelegateGenerator.dll"))];
		ITaskItem[] analyzerRefs = [.. availableAnalyzers.Take(analyzerCount)];
		string? previous = Environment.GetEnvironmentVariable("DOTNET_ROOT");
		try
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", pack.DotNetRoot);
			string content = ProjectDataWriter.BuildContent(
				projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
				sliceDimensions: [MakeKvp("TargetFramework", "net10.0")],
				properties: null, commandLineArguments: null, sourceFiles: null,
				metadataReferences: [MakeItem(Path.Combine(packRoot, "ref", "net10.0", "System.Sample.dll"))],
				analyzerReferences: analyzerRefs, analyzerConfigFiles: null, additionalFiles: null);
			ProductDataFromProjectDataAssembly.CachePathResolver resolver = new(
				sdkVersion: null, sdkPath: null, dotnetRoots: [pack.DotNetRoot], nugetFolders: [], netFxRefRoot: null);
			using StringReader reader = new(content);
			var slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
				reader, resolver, pack.Root, projectFile, expectedProjectFilePath: null,
				stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

			Assert.Equal(
				analyzerRefs.Select(item => item.ItemSpec).Order(StringComparer.OrdinalIgnoreCase),
				Assert.Single(slices).AnalyzerReferences.Order(StringComparer.OrdinalIgnoreCase));
		}
		finally
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", previous);
		}
	}

	[Theory]
	[InlineData("EnableHotReloadInRuntimeConfigDevFile", "false")]
	[InlineData("HotReloadAutoRestart", "true")]
	[InlineData("MetadataUpdaterSupport", "false")]
	[InlineData("PublishAot", "true")]
	[InlineData("PublishTrimmed", "true")]
	[InlineData("StartupHookSupport", "false")]
	[InlineData("Optimize", "true")]
	[InlineData("DebugSymbols", "false")]
	[InlineData("IntermediateOutputPath", "obj/Debug/net10.0/")]
	[InlineData("HotReloadBrowserToolsEnabled", "true")]
	[InlineData("HotReloadBrowserToolsEnabled", "false")]
	[InlineData("WebAssemblyHotReloadCapabilities", "Baseline;AddMethodToExistingType")]
	public async Task FullRoundTrip_PreservesHotReloadProperties(string name, string value)
	{
		Assert.Contains(name, ProjectProperties.All);
		string projectFile = Path.GetFullPath("App.csproj");
		string content = ProjectDataWriter.BuildContent(
			projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
			sliceDimensions: null, properties: [MakeKvp(name, value)],
			commandLineArguments: null, sourceFiles: null, metadataReferences: null,
			analyzerReferences: null, analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

		using StringReader reader = new(content);
		var slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
			reader, new ProductDataFromProjectDataAssembly.CachePathResolver(),
			Path.GetDirectoryName(projectFile)!, projectFile, expectedProjectFilePath: null,
			stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(value, Assert.Single(slices).Properties[name]);
	}

	[Theory, WorkItem("https://github.com/microsoft/vscode-dotnettools/issues/3979")]
	[InlineData(null)]
	[InlineData("dotnet")]
	[InlineData("dotnet.exe")]
	public async Task FullRoundTrip_RelocatesDotNetExecEntryAssembly(string? absoluteHostFileName)
	{
		string writtenDirectory = Path.GetFullPath("original-project");
		string relocatedDirectory = Path.GetFullPath("relocated-project");
		string command = absoluteHostFileName is null ? "dotnet" : Path.Combine(Path.GetFullPath("dotnet-host"), absoluteHostFileName);
		string outputPath = Path.Combine("bin", "app output", "App.dll");
		string workingDirectory = "run directory";
		string targetPath = Path.Combine(writtenDirectory, outputPath);
		const string suffix = """ --option="two words" --path="C:\literal\argument" """;

		string content = ProjectDataWriter.BuildContent(
			Path.Combine(writtenDirectory, "App.csproj"), writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
			sliceDimensions: null,
			properties:
			[
				MakeKvp("TargetPath", targetPath),
				MakeKvp("RunCommand", command),
				MakeKvp("RunArguments", $"exec \"{targetPath}\"{suffix}"),
				MakeKvp("RunWorkingDirectory", Path.Combine(writtenDirectory, workingDirectory)),
			],
			commandLineArguments: null, sourceFiles: null, metadataReferences: null,
			analyzerReferences: null, analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

		Assert.StartsWith("version=2.6\n", content);
		Assert.DoesNotContain("original-project", content);
		var properties = await ReadPropertiesAsync(content, relocatedDirectory);
		Assert.Equal(command, properties["RunCommand"]);
		Assert.Equal($"exec \"{Path.Combine(relocatedDirectory, outputPath)}\"{suffix}", properties["RunArguments"]);
		Assert.Equal(Path.Combine(relocatedDirectory, workingDirectory), properties["RunWorkingDirectory"]);
	}

	[Fact, WorkItem("https://github.com/microsoft/vscode-dotnettools/issues/4013")]
	public async Task FullRoundTrip_PreservesResponseFileArgumentsInOrderAndRelocatesThem()
	{
		string writtenDirectory = Path.GetFullPath("original-project");
		string relocatedDirectory = Path.GetFullPath("relocated-project");

		string content = ProjectDataWriter.BuildContent(
			Path.Combine(writtenDirectory, "App.csproj"), writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
			sliceDimensions: null, properties: null,
			commandLineArguments:
			[
				"/nullable:disable",
				"@" + Path.Combine(writtenDirectory, "csc.rsp"),
				"@\"" + Path.Combine(writtenDirectory, "build files", "extra.rsp") + "\"",
				"@" + Path.Combine("shared", "relative.rsp"),
				"/warnaserror+",
			],
			sourceFiles: null, metadataReferences: null,
			analyzerReferences: null, analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

		Assert.Contains(
			"[commandLineArguments]\n/nullable:disable\n@<PATH>csc.rsp\n@<PATH>build files/extra.rsp\n@<PATH>shared/relative.rsp\n/warnaserror+\n",
			content);
		Assert.DoesNotContain("original-project", content);

		using StringReader reader = new(content);
		var slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
			reader, new ProductDataFromProjectDataAssembly.CachePathResolver(),
			relocatedDirectory, Path.Combine(relocatedDirectory, "App.csproj"), expectedProjectFilePath: null,
			stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

		Assert.Equal(
			[
				"/nullable:disable",
				"@" + Path.Combine(relocatedDirectory, "csc.rsp"),
				"@" + Path.Combine(relocatedDirectory, "build files", "extra.rsp"),
				"@" + Path.Combine(relocatedDirectory, "shared", "relative.rsp"),
				"/warnaserror+",
			],
			Assert.Single(slices).CommandLineArguments);
	}

	[Fact, WorkItem("https://github.com/microsoft/vscode-dotnettools/issues/4013")]
	public async Task FullRoundTrip_MultiTarget_PreservesCommandLineArgumentOrderPerTarget()
	{
		// The response file follows a per-target /nullable switch, so it must still follow it after
		// merging: the compiler expands it in place and the last /nullable wins.
		string[] net8Arguments = ["/noconfig", "/nullable:disable", "@<PATH>csc.rsp", "/unsafe-"];
		string[] net9Arguments = ["/noconfig", "/nullable:annotations", "@<PATH>csc.rsp", "/unsafe-"];

		static string Slice(string targetFramework, string[] arguments)
			=> string.Join("\n",
				"[project]", "project=App.csproj", "language=C#",
				"[sliceDimensions]", "TargetFramework=" + targetFramework,
				"[commandLineArguments]", string.Join("\n", arguments),
				"");

		using StringWriter mergedWriter = new();
		ProjectDataMerger.WriteMergedContent(
			mergedWriter,
			[ProjectDataMerger.ParseSlice(Slice("net8.0", net8Arguments)), ProjectDataMerger.ParseSlice(Slice("net9.0", net9Arguments))],
			targetFrameworks: "net8.0;net9.0");
		string mergedContent = mergedWriter.ToString().Replace("\r\n", "\n");

		string sharedPart = mergedContent.Substring(0, mergedContent.IndexOf(CacheFormat.SliceSeparator, StringComparison.Ordinal));
		Assert.DoesNotContain("[commandLineArguments]", sharedPart);

		string projectDirectory = Path.GetFullPath("multi-target-project");
		using StringReader reader = new(mergedContent);
		var slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
			reader, new ProductDataFromProjectDataAssembly.CachePathResolver(),
			projectDirectory, Path.Combine(projectDirectory, "App.csproj"), expectedProjectFilePath: null,
			stringPool: null, cancellationToken: TestContext.Current.CancellationToken);
		var snapshots = ProductDataFromProjectDataAssembly.ProjectDataSnapshotFactory.CreateSnapshots(slices);

		string responseFile = "@" + Path.Combine(projectDirectory, "csc.rsp");
		Assert.Equal(
			net8Arguments.Select(arg => arg == "@<PATH>csc.rsp" ? responseFile : arg),
			GetCommandLineArguments(snapshots, "net8.0"));
		Assert.Equal(
			net9Arguments.Select(arg => arg == "@<PATH>csc.rsp" ? responseFile : arg),
			GetCommandLineArguments(snapshots, "net9.0"));

		static IEnumerable<string> GetCommandLineArguments(ImmutableArray<ProductDataFromProjectDataAssembly.ProjectDataSnapshot> snapshots, string targetFramework)
			=> Assert.Single(snapshots, s => s.Dimensions.GetValueOrDefault("TargetFramework") == targetFramework)
				.ItemsByType[ProjectItems.CommandLineArgument]
				.Select(item => item.ItemSpec);
	}

	[Fact, WorkItem("https://github.com/microsoft/vscode-dotnettools/issues/3979")]
	public async Task FullRoundTrip_DoesNotRebaseExecArgumentsForCustomLauncher()
	{
		string writtenDirectory = Path.GetFullPath("original-project");
		string command = Path.Combine(Path.GetFullPath("tools"), "launcher");
		string targetPath = Path.Combine(writtenDirectory, "bin", "App.dll");
		string arguments = $"exec \"{targetPath}\"";

		string content = ProjectDataWriter.BuildContent(
			Path.Combine(writtenDirectory, "App.csproj"), writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
			sliceDimensions: null,
			properties:
			[
				MakeKvp("TargetPath", targetPath),
				MakeKvp("RunCommand", command),
				MakeKvp("RunArguments", arguments),
			],
			commandLineArguments: null, sourceFiles: null, metadataReferences: null,
			analyzerReferences: null, analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

		var properties = await ReadPropertiesAsync(content, Path.GetFullPath("relocated-project"));
		Assert.Equal(arguments, properties["RunArguments"]);
	}

	[Theory, WorkItem("https://github.com/microsoft/vscode-dotnettools/issues/3979")]
	[InlineData("custom-launcher")]
	[InlineData("./tools/launcher")]
	public async Task FullRoundTrip_PreservesOpaqueLaunchValues(string command)
	{
		string projectDirectory = Path.GetFullPath("project");
		string relativeDirectory = Path.Combine("run", "here");
		const string arguments = "exec \"<PATH>literal\" --value=\"one\\two\" --text=%0A\r\n--flag=yes";
		string content = ProjectDataWriter.BuildContent(
			Path.Combine(projectDirectory, "App.csproj"), writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
			sliceDimensions: null,
			properties:
			[
				MakeKvp("RunCommand", command),
				MakeKvp("RunArguments", arguments),
				MakeKvp("RunWorkingDirectory", relativeDirectory),
			],
			commandLineArguments: null, sourceFiles: null, metadataReferences: null,
			analyzerReferences: null, analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

		var properties = await ReadPropertiesAsync(content, projectDirectory);
		Assert.Equal(command, properties["RunCommand"]);
		Assert.Equal(arguments, properties["RunArguments"]);
		Assert.Equal(relativeDirectory, properties["RunWorkingDirectory"]);
	}

	private static async Task<ProductDataFromProjectDataAssembly.KeyValueCollection> ReadPropertiesAsync(string content, string projectDirectory)
	{
		using StringReader reader = new(content);
		var slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
			reader, new ProductDataFromProjectDataAssembly.CachePathResolver(),
			projectDirectory, Path.Combine(projectDirectory, "App.csproj"), expectedProjectFilePath: null,
			stringPool: null, cancellationToken: TestContext.Current.CancellationToken);
		return Assert.Single(ProductDataFromProjectDataAssembly.ProjectDataSnapshotFactory.CreateSnapshots(slices)).Properties;
	}

	[Fact]
	public async Task FullRoundTrip_FrameworkPackEntries_AreReconstructedAfterRead()
	{
		// Arrange a synthetic ref pack with two managed and one analyzer entry.
		using TempPack pack = TempPack.Create(
			packName: "Test.Equivalence.App.Ref",
			packVersion: "10.0.7",
			managed: ["System.Sample.dll", "Other.dll"],
			analyzers: ["Sample.Analyzer.dll"]);

		string projectFile = Path.Combine(pack.Root, "App.csproj");

		// Hand the writer a mix of pack-rooted refs (which it will divert to [frameworkPacks])
		// and one explicit NuGet ref (which it will keep inline).
		string packRefRoot = Path.Combine(pack.DotNetRoot, "packs", "Test.Equivalence.App.Ref", "10.0.7");
		string packDll1 = Path.Combine(packRefRoot, "ref", "net10.0", "System.Sample.dll");
		string packDll2 = Path.Combine(packRefRoot, "ref", "net10.0", "Other.dll");
		string packAnalyzer = Path.Combine(packRefRoot, "analyzers", "dotnet", "cs", "Sample.Analyzer.dll");
		string nugetDll = @"C:\nuget\foo\1.0\lib\net10.0\Foo.dll";

		ITaskItem[] metadataRefs = [MakeItem(packDll1), MakeItem(packDll2), MakeItem(nugetDll)];
		ITaskItem[] analyzerRefs = [MakeItem(packAnalyzer)];

		ITaskItem[] sliceDimensions = [MakeKvp("TargetFramework", "net10.0")];

		string previous = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? string.Empty;
		try
		{
			// The writer still consults DOTNET_ROOT to discover whether a ref-pack-rooted file
			// should be diverted into [frameworkPacks]; isolate this from the host env so a
			// developer machine with a real install doesn't poison the synthetic pack lookup.
			Environment.SetEnvironmentVariable("DOTNET_ROOT", pack.DotNetRoot);

			string content = ProjectDataWriter.BuildContent(
				projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
				sliceDimensions: sliceDimensions,
				properties: null, commandLineArguments: null,
				sourceFiles: null,
				metadataReferences: metadataRefs,
				analyzerReferences: analyzerRefs,
				analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

			// Sanity: writer produced version=2 + a [frameworkPacks] section, and dropped pack DLLs.
			Assert.Contains("version=2", content);
			Assert.Contains("[frameworkPacks]", content);
			Assert.Contains("Test.Equivalence.App.Ref", content);
			Assert.DoesNotContain("System.Sample.dll", content);
			Assert.DoesNotContain("Other.dll", content);
			Assert.Contains("Test.Equivalence.App.Ref/Sample.Analyzer.dll", content);

			// Round-trip read against an isolated resolver that only sees the synthetic
			// dotnet root — never the host install. This is critical on dev / CI machines
			// where /usr/share/dotnet/packs or C:\Program Files\dotnet\packs contains real
			// targeting packs that would silently leak into the FrameworkList.xml lookup.
			ProductDataFromProjectDataAssembly.CachePathResolver readerResolver = new(
				sdkVersion: null,
				sdkPath: null,
				dotnetRoots: [pack.DotNetRoot],
				nugetFolders: [],
				netFxRefRoot: null);
			using StringReader reader = new(content);
			ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData> slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
				reader, readerResolver, Path.GetDirectoryName(projectFile)!, projectFile, expectedProjectFilePath: null, stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

			Assert.Single(slices);
			ProductDataFromProjectDataAssembly.CachedSliceData slice = slices[0];

			// Materialized metadata refs: the explicit NuGet ref + both pack DLLs (re-expanded).
			HashSet<string> metaBasenames = [.. slice.MetadataReferences.Select(r => Path.GetFileName(r.FilePath))];
			Assert.Equal(3, slice.MetadataReferences.Length);
			Assert.Contains("Foo.dll", metaBasenames);
			Assert.Contains("System.Sample.dll", metaBasenames);
			Assert.Contains("Other.dll", metaBasenames);

			// Materialized analyzer refs: the pack analyzer.
			Assert.Single(slice.AnalyzerReferences);
			Assert.EndsWith("Sample.Analyzer.dll", slice.AnalyzerReferences[0]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", previous);
		}
	}

	[Fact]
	public async Task FullRoundTrip_NetSdkAnalyzerEntries_AreReconstructedAfterRead()
	{
		// Arrange a synthetic dotnet root with an SDK install that contains an
		// analyzer DLL and a global config under <DOTNET>/sdk/<ver>/Sdks/...
		string root = Path.Combine(TempPathUtilities.GetTempPath(), "lscache-netsdk-rt-" + Guid.NewGuid().ToString("N"));
		string dotnetRoot = Path.Combine(root, "dotnet");
		string sdkVersion = "10.0.202";
		string sdkAnalyzerDir = Path.Combine(dotnetRoot, "sdk", sdkVersion, "Sdks", "Microsoft.NET.Sdk", "analyzers");
		string sdkConfigDir = Path.Combine(sdkAnalyzerDir, "build", "config");
		Directory.CreateDirectory(sdkAnalyzerDir);
		Directory.CreateDirectory(sdkConfigDir);
		string analyzerDll = Path.Combine(sdkAnalyzerDir, "Microsoft.CodeAnalysis.NetAnalyzers.dll");
		string configFile = Path.Combine(sdkConfigDir, "analysislevel_10_default.globalconfig");
		File.WriteAllText(analyzerDll, string.Empty);
		File.WriteAllText(configFile, string.Empty);

		string projectFile = Path.Combine(root, "App.csproj");
		ITaskItem[] sliceDimensions = [MakeKvp("TargetFramework", "net10.0")];

		string previous = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? string.Empty;
		try
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);

			string content = ProjectDataWriter.BuildContent(
				projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
				sliceDimensions: sliceDimensions,
				properties: null, commandLineArguments: null,
				sourceFiles: null,
				metadataReferences: null,
				analyzerReferences: [MakeItem(analyzerDll)],
				analyzerConfigFiles: [configFile],
				additionalFiles: null, projectReferences: null);

			// Sanity: the writer dropped the SDK version from both paths and wrote them
			// under the <NETSDK> sentinel. The version literal must not appear anywhere
			// in the SDK-shipped path encoding.
			Assert.Contains("<NETSDK>/Sdks/Microsoft.NET.Sdk/analyzers", content);
			Assert.DoesNotContain($"sdk/{sdkVersion}", content);

			// Reader must be SDK-bound. Constructing without a binding would throw
			// when expanding <NETSDK>; this is the required call shape for any
			// consumer of cache files containing SDK content.
			ProductDataFromProjectDataAssembly.CachePathResolver readerResolver = new(sdkVersion);
			using StringReader reader = new(content);
			ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData> slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
				reader, readerResolver, Path.GetDirectoryName(projectFile)!, projectFile, expectedProjectFilePath: null, stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

			Assert.Single(slices);
			ProductDataFromProjectDataAssembly.CachedSliceData slice = slices[0];

			// Materialized analyzer ref reconstructs the original absolute path.
			Assert.Single(slice.AnalyzerReferences);
			Assert.Equal(analyzerDll, slice.AnalyzerReferences[0]);

			// Materialized config file likewise.
			Assert.Single(slice.AnalyzerConfigFiles);
			Assert.Equal(configFile, slice.AnalyzerConfigFiles[0]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", previous);
			try { Directory.Delete(root, recursive: true); } catch { }
		}
	}

	[Fact]
	public async Task FullRoundTrip_NetSdkContent_ReaderWithoutBinding_SkipsNetSdkEntries()
	{
		// Demonstrates the contract: a cache file containing <NETSDK> entries
		// is still readable without an SDK binding. The reader skips any
		// <NETSDK>-prefixed entries and logs a warning — the rest of the
		// cache loads normally and the analyzer list is simply empty.
		string root = Path.Combine(TempPathUtilities.GetTempPath(), "lscache-netsdk-rt-" + Guid.NewGuid().ToString("N"));
		string dotnetRoot = Path.Combine(root, "dotnet");
		string sdkAnalyzerDir = Path.Combine(dotnetRoot, "sdk", "10.0.202", "Sdks", "Microsoft.NET.Sdk", "analyzers");
		Directory.CreateDirectory(sdkAnalyzerDir);
		string analyzerDll = Path.Combine(sdkAnalyzerDir, "Foo.dll");
		File.WriteAllText(analyzerDll, string.Empty);

		string projectFile = Path.Combine(root, "App.csproj");
		string previous = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? string.Empty;
		try
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", dotnetRoot);

			string content = ProjectDataWriter.BuildContent(
				projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
				sliceDimensions: [MakeKvp("TargetFramework", "net10.0")],
				properties: null, commandLineArguments: null,
				sourceFiles: null, metadataReferences: null,
				analyzerReferences: [MakeItem(analyzerDll)],
				analyzerConfigFiles: null, additionalFiles: null, projectReferences: null);

			ProductDataFromProjectDataAssembly.CachePathResolver readerResolver = new(); // no binding
			Assert.False(readerResolver.IsNetSdkBound);
			using StringReader reader = new(content);

			ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData> slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
				reader, readerResolver, Path.GetDirectoryName(projectFile)!, projectFile, expectedProjectFilePath: null, stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

			// Cache reads successfully. <NETSDK> analyzer entries are skipped
			// (no SDK binding), so the analyzer list is empty. The slice itself
			// is present — the rest of the project data is intact.
			Assert.Single(slices);
			Assert.Empty(slices[0].AnalyzerReferences);
		}
		finally
		{
			Environment.SetEnvironmentVariable("DOTNET_ROOT", previous);
			try { Directory.Delete(root, recursive: true); } catch { }
		}
	}

	[Fact]
	public async Task FullRoundTrip_NuGetFrameworkPackEntries_AreReconstructedAfterRead()
	{
		using TempNuGetPack pack = TempNuGetPack.Create(
			packName: "Microsoft.NETCore.App.Ref",
			packVersion: "8.0.26",
			targetFramework: "net8.0",
			managed: ["System.Runtime.dll", "System.Collections.dll"],
			analyzers: ["Framework.Analyzer.dll"]);

		string projectFile = Path.Combine(pack.Root, "App.csproj");
		string packageRoot = Path.Combine(pack.NuGetRoot, "microsoft.netcore.app.ref", "8.0.26");
		string packDll1 = Path.Combine(packageRoot, "ref", "net8.0", "System.Runtime.dll");
		string packDll2 = Path.Combine(packageRoot, "ref", "net8.0", "System.Collections.dll");
		string packAnalyzer = Path.Combine(packageRoot, "analyzers", "dotnet", "cs", "Framework.Analyzer.dll");
		ITaskItem[] sliceDimensions = [MakeKvp("TargetFramework", "net8.0")];

		string previousNuGet = Environment.GetEnvironmentVariable("NUGET_PACKAGES") ?? string.Empty;
		try
		{
			// Writer still consults NUGET_PACKAGES when classifying refs into [frameworkPacks];
			// isolate from the host env so a real ~/.nuget/packages cache doesn't influence the
			// classification of our synthetic pack paths.
			Environment.SetEnvironmentVariable("NUGET_PACKAGES", pack.NuGetRoot);

			string content = ProjectDataWriter.BuildContent(
				projectFile, writeHeader: true, isPrimary: true, lastDtbSucceeded: true,
				sliceDimensions: sliceDimensions,
				properties: null, commandLineArguments: null,
				sourceFiles: null,
				metadataReferences:
				[
					MakeItem(packDll1, nuGetPackageId: "Microsoft.NETCore.App.Ref", nuGetPackageVersion: "8.0.26", frameworkReferenceName: "Microsoft.NETCore.App"),
					MakeItem(packDll2, nuGetPackageId: "Microsoft.NETCore.App.Ref", nuGetPackageVersion: "8.0.26", frameworkReferenceName: "Microsoft.NETCore.App"),
				],
				analyzerReferences: [MakeItem(packAnalyzer, nuGetPackageId: "Microsoft.NETCore.App.Ref", nuGetPackageVersion: "8.0.26", frameworkReferenceName: "Microsoft.NETCore.App")],
				analyzerConfigFiles: null, additionalFiles: null, projectReferences: null,
				capabilities: null);

			Assert.Contains("[frameworkPacks]", content);
			Assert.DoesNotContain("[nugetFrameworkPacks]", content);
			Assert.Contains("Microsoft.NETCore.App.Ref", content);
			Assert.DoesNotContain("System.Runtime.dll", content);
			Assert.DoesNotContain("8.0.26/ref/net8.0", content);

			// Use the test seam so the reader only sees our synthetic NuGet root. The default
			// resolver would also probe `/usr/share/dotnet/packs/Microsoft.NETCore.App.Ref/...`
			// (or `C:\Program Files\dotnet\packs\...`) and, on a machine with a real .NET 8 SDK
			// install, that pack's FrameworkList.xml would expand to its full ~163-entry inventory
			// instead of the two entries we wrote.
			ProductDataFromProjectDataAssembly.CachePathResolver readerResolver = new(
				sdkVersion: "10.0.100",
				sdkPath: pack.SdkPath,
				dotnetRoots: [],
				nugetFolders: [pack.NuGetRoot],
				netFxRefRoot: null);
			using StringReader reader = new(content);
			ImmutableArray<ProductDataFromProjectDataAssembly.CachedSliceData> slices = await ProductDataFromProjectDataAssembly.CacheFileReader.ReadFromAsync(
				reader, readerResolver, Path.GetDirectoryName(projectFile)!, projectFile, expectedProjectFilePath: null, stringPool: null, cancellationToken: TestContext.Current.CancellationToken);

			Assert.Single(slices);
			ProductDataFromProjectDataAssembly.CachedSliceData slice = slices[0];
			HashSet<string> metaBasenames = [.. slice.MetadataReferences.Select(r => Path.GetFileName(r.FilePath))];
			Assert.Equal(2, slice.MetadataReferences.Length);
			Assert.Contains("System.Runtime.dll", metaBasenames);
			Assert.Contains("System.Collections.dll", metaBasenames);
			Assert.Single(slice.AnalyzerReferences);
			Assert.EndsWith("Framework.Analyzer.dll", slice.AnalyzerReferences[0]);
		}
		finally
		{
			Environment.SetEnvironmentVariable("NUGET_PACKAGES", previousNuGet);
		}
	}

	private static ITaskItem MakeItem(
		string identity,
		string? nuGetPackageId = null,
		string? nuGetPackageVersion = null,
		string? frameworkReferenceName = null)
	{
		var mock = new Mock<ITaskItem>();
		mock.Setup(i => i.ItemSpec).Returns(identity);
		mock.Setup(i => i.GetMetadata("Aliases")).Returns(string.Empty);
		mock.Setup(i => i.GetMetadata("EmbedInteropTypes")).Returns(string.Empty);
		mock.Setup(i => i.GetMetadata("Value")).Returns(string.Empty);
		mock.Setup(i => i.GetMetadata("NuGetPackageId")).Returns(nuGetPackageId ?? string.Empty);
		mock.Setup(i => i.GetMetadata("NuGetPackageVersion")).Returns(nuGetPackageVersion ?? string.Empty);
		mock.Setup(i => i.GetMetadata("FrameworkReferenceName")).Returns(frameworkReferenceName ?? string.Empty);
		return mock.Object;
	}

	private static ITaskItem MakeKvp(string key, string value)
	{
		var mock = new Mock<ITaskItem>();
		mock.Setup(i => i.ItemSpec).Returns(key);
		mock.Setup(i => i.GetMetadata("Value")).Returns(value);
		return mock.Object;
	}

	private sealed class TempPack : IDisposable
	{
		public string Root { get; }
		public string DotNetRoot { get; }

		private TempPack(string root, string dotnetRoot)
		{
			this.Root = root;
			this.DotNetRoot = dotnetRoot;
		}

		public static TempPack Create(string packName, string packVersion, IEnumerable<string> managed, IEnumerable<string> analyzers)
		{
			string root = Path.Combine(TempPathUtilities.GetTempPath(), "lscache-rt-" + Guid.NewGuid().ToString("N"));
			string dotnetRoot = Path.Combine(root, "dotnet");
			string packDir = Path.Combine(dotnetRoot, "packs", packName, packVersion);
			string dataDir = Path.Combine(packDir, "data");
			string refDir = Path.Combine(packDir, "ref", "net10.0");
			string analyzerDir = Path.Combine(packDir, "analyzers", "dotnet", "cs");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(refDir);
			Directory.CreateDirectory(analyzerDir);

			System.Text.StringBuilder sb = new();
			sb.Append("<FileList>");
			foreach (string m in managed)
			{
				sb.Append($"<File Type=\"Managed\" Path=\"ref/net10.0/{m}\" AssemblyName=\"{Path.GetFileNameWithoutExtension(m)}\" />");
				File.WriteAllText(Path.Combine(refDir, m), string.Empty);
			}
			foreach (string a in analyzers)
			{
				sb.Append($"<File Type=\"Analyzer\" Language=\"cs\" Path=\"analyzers/dotnet/cs/{a}\" />");
				File.WriteAllText(Path.Combine(analyzerDir, a), string.Empty);
			}
			sb.Append("</FileList>");
			File.WriteAllText(Path.Combine(dataDir, "FrameworkList.xml"), sb.ToString());

			return new TempPack(root, dotnetRoot);
		}

		public void Dispose()
		{
			try { Directory.Delete(this.Root, recursive: true); } catch { }
		}
	}

	private sealed class TempNuGetPack : IDisposable
	{
		public string Root { get; }
		public string NuGetRoot { get; }
		public string SdkPath { get; }

		private TempNuGetPack(string root, string nugetRoot, string sdkPath)
		{
			this.Root = root;
			this.NuGetRoot = nugetRoot;
			this.SdkPath = sdkPath;
		}

		public static TempNuGetPack Create(string packName, string packVersion, string targetFramework, IEnumerable<string> managed, IEnumerable<string> analyzers)
		{
			string root = Path.Combine(TempPathUtilities.GetTempPath(), "lscache-nuget-rt-" + Guid.NewGuid().ToString("N"));
			string nugetRoot = Path.Combine(root, "nuget");
			string sdkPath = Path.Combine(root, "dotnet", "sdk", "10.0.100");
			Directory.CreateDirectory(sdkPath);
			File.WriteAllText(
				Path.Combine(sdkPath, "Microsoft.NETCoreSdk.BundledVersions.props"),
				$"""
				<Project>
				  <ItemGroup>
				    <KnownFrameworkReference Include="Microsoft.NETCore.App" TargetFramework="{targetFramework}" TargetingPackName="{packName}" TargetingPackVersion="{packVersion}" />
				  </ItemGroup>
				</Project>
				""");

			string packDir = Path.Combine(nugetRoot, packName.ToLowerInvariant(), packVersion);
			string dataDir = Path.Combine(packDir, "data");
			string refDir = Path.Combine(packDir, "ref", targetFramework);
			string analyzerDir = Path.Combine(packDir, "analyzers", "dotnet", "cs");
			Directory.CreateDirectory(dataDir);
			Directory.CreateDirectory(refDir);
			Directory.CreateDirectory(analyzerDir);

			System.Text.StringBuilder sb = new();
			sb.Append("<FileList>");
			foreach (string m in managed)
			{
				sb.Append($"<File Type=\"Managed\" Path=\"ref/{targetFramework}/{m}\" AssemblyName=\"{Path.GetFileNameWithoutExtension(m)}\" />");
				File.WriteAllText(Path.Combine(refDir, m), string.Empty);
			}
			foreach (string a in analyzers)
			{
				sb.Append($"<File Type=\"Analyzer\" Language=\"cs\" Path=\"analyzers/dotnet/cs/{a}\" />");
				File.WriteAllText(Path.Combine(analyzerDir, a), string.Empty);
			}
			sb.Append("</FileList>");
			File.WriteAllText(Path.Combine(dataDir, "FrameworkList.xml"), sb.ToString());

			return new TempNuGetPack(root, nugetRoot, sdkPath);
		}

		public void Dispose()
		{
			try { Directory.Delete(this.Root, recursive: true); } catch { }
		}
	}
}

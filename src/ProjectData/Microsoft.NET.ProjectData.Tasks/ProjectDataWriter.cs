// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Frozen;
using System.Text;
using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

internal static class ProjectDataWriter
{
	internal const string DotNetPacksPrefix = PathSentinels.Dotnet + "/packs/";
	internal const string NetFxRefPrefix = PathSentinels.NetFxRef + "/";
	internal const string NuGetPrefix = PathSentinels.Nuget + "/";
	internal const string MissingNetFrameworkReferenceAssembliesReason = "MissingNetFrameworkReferenceAssemblies";
	private const string NetCoreAppIgnoredStrongNameWarning = "8002";
	private static readonly StringComparer PathComparer = StringComparers.Paths;
	private static readonly FrozenSet<string> ExcludedCapabilities = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
	{
		"AllTargetOutputGroups", "AppServicePublish", "AspNetCoreInProcessHosting", "AssemblyReferences",
		"BuildWindowsDesktopTarget", "COMReferences", "CSharp", "DeclaredSourceItems",
		"DotNetCoreRazorConfiguration", "DynamicDependentFile", "DynamicFileNesting",
		"GenerateDocumentationFile", "LanguageService", "Managed", "NetSdkOCIImageBuild", "OutputGroups",
		"ProjectReferences", "ReferencesFolder", "RelativePathDerivedDefaultNamespace",
		"SharedProjectReferences", "SingleFileGenerators", "SupportHierarchyContextSvc",
		"SupportsComputeRunCommand", "SupportsTypeScriptNuGet", "UserSourceItems",
		"VisualStudioWellKnownOutputGroups", "WebNestingDefaults",
	}.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
	private static readonly FrozenSet<string> RequiredProperties = ProjectProperties.Required.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
	private static readonly int CurrentMajorVersion = ForwardCompat.TryParseVersion(CacheFormat.VersionHeader, out int major, out _) ? major : throw new InvalidOperationException();

	internal static void WriteContent(TextWriter writer, WriteProjectDataSliceTask task)
		=> WriteContent(writer, task, task.ReportDuplicateItem);

	internal static void WriteContent(
		TextWriter writer,
		WriteProjectDataSliceTask task,
		Action<ProjectDataDuplicateItemDiagnostic>? duplicateItemReporter)
	{
		CachePathResolver resolver = new(task.ProjectFilePath);
		if (task.WriteHeader)
		{
			writer.WriteLine(CacheFormat.VersionHeader);
			writer.WriteLine();
			writer.WriteLine("# This file caches language service data to improve the performance of C# Dev Kit.");
			writer.WriteLine("# It is not intended for manual editing. It can safely be deleted and will be");
			writer.WriteLine("# regenerated automatically. For more information, see https://aka.ms/lscache");
			writer.WriteLine("#");
			writer.WriteLine("# To control where cache files are stored, use the following VS Code setting:");
			writer.WriteLine("#   \"dotnet.projectsystem.cacheInProjectFolder\": true");
			writer.WriteLine();
		}

		writer.WriteLine(CacheFormat.SectionHeader(CacheFormat.Sections.Project));
		writer.WriteLine(CacheFormat.ProjectHeaderPrefix + resolver.ToPortable(task.ProjectFilePath));
		writer.WriteLine(CacheFormat.LanguagePrefix + "C#");
		if (task.IsPrimary) writer.WriteLine(CacheFormat.PrimaryMarker);
		if (task.LastDtbSucceeded) writer.WriteLine(CacheFormat.LastDtbSucceededMarker);
		WriteSection(writer, CacheFormat.Sections.SliceDimensions,
			ToSortedKvps(task.SliceDimensions).Select(static pair => pair.Key + "=" + pair.Value));
		WriteSection(writer, CacheFormat.Sections.Properties,
			ToSortedKvps(task.Properties)
			.Where(pair => pair.Value != "*Undefined*"
				&& !pair.Key.Equals(ProjectProperties.SolutionPath, StringComparison.OrdinalIgnoreCase)
				&& (!string.IsNullOrWhiteSpace(pair.Value) || RequiredProperties.Contains(pair.Key)))
			.Select(pair => pair.Key + "=" + resolver.MakePortable(pair.Value)));
		TargetFramework target = new(
			GetItemValue(task.SliceDimensions, ProjectProperties.TargetFramework)
				?? GetItemValue(task.Properties, ProjectProperties.TargetFramework),
			GetItemValue(task.Properties, ProjectProperties.TargetFrameworkIdentifier),
			GetItemValue(task.Properties, ProjectProperties.TargetFrameworkVersion));
		List<string> arguments =
		[
			.. (task.CommandLineArguments ?? [])
				.Where(argument => argument is not null
					&& !IsFileArgument(argument)
					&& !argument.StartsWith("/preferreduilang:", StringComparison.OrdinalIgnoreCase)
					&& !argument.StartsWith("-preferreduilang:", StringComparison.OrdinalIgnoreCase)
					&& !argument.StartsWith("/platform:", StringComparison.OrdinalIgnoreCase)
					&& !argument.StartsWith("-platform:", StringComparison.OrdinalIgnoreCase))
				.Select(argument => NormalizeCommandLineArgument(argument, target.Identifier))
				.Where(static argument => !string.IsNullOrEmpty(argument))
				.Select(resolver.MakePortable),
		];
		WriteSection(writer, CacheFormat.Sections.CommandLineArguments, arguments, required: true);
		SortedSet<string> frameworkPacks = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> frameworkAnalyzers = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> sdkAnalyzerPacks = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> policies = BuildSdkAnalyzerConfigPolicy(task.SdkAnalyzerConfigPolicy, target);
		List<KeyValuePair<string, ITaskItem>> metadata = PrepareMetadataRefs(
			task.MetadataReferences, resolver, frameworkPacks, target);
		List<string> analyzers = PrepareAnalyzerRefs(
			task.AnalyzerReferences, resolver, frameworkPacks, sdkAnalyzerPacks,
			task.SdkKnownAnalyzerPacks, target, task.ProjectFilePath,
			duplicateItemReporter, frameworkAnalyzers);
		List<string> analyzerConfigs = PreparePaths(
			AnalyzerConfigFileFilter.Prepare(
				task.AnalyzerConfigFiles, resolver, task.SourceFiles, policies.Count > 0),
			CacheFormat.Sections.AnalyzerConfigFiles, task.ProjectFilePath, duplicateItemReporter);

		WriteItemSection(writer, CacheFormat.Sections.SourceFiles, task.SourceFiles, resolver,
			task.ProjectFilePath, duplicateItemReporter, required: true, EmitSourceMetadata,
			skipIfAllItemsInvalid: true);
		WriteSection(writer, CacheFormat.Sections.FrameworkPacks, frameworkPacks);
		if (frameworkPacks.Count > 0)
		{
			// The fingerprint lets readers reject an allow-list carried forward after its inputs changed.
			WriteSection(writer, CacheFormat.Sections.FrameworkAnalyzerReferences,
				FrameworkAnalyzerSelection.GetFingerprintLines(
					FrameworkAnalyzerSelection.GetInterceptorsNamespaces(arguments), frameworkPacks)
				.Concat(frameworkAnalyzers), required: true);
		}

		WriteMetadataSection(writer, metadata);
		WriteSection(writer, CacheFormat.Sections.SdkAnalyzerPacks, sdkAnalyzerPacks);
		WriteSection(writer, CacheFormat.Sections.AnalyzerReferences, analyzers, required: true, compress: true);
		WriteSection(writer, CacheFormat.Sections.SdkAnalyzerConfigPolicy, policies);
		WriteSection(writer, CacheFormat.Sections.AnalyzerConfigFiles, analyzerConfigs, compress: true);
		WriteSection(writer, CacheFormat.Sections.AdditionalFiles, PreparePaths(
			task.AdditionalFiles ?? [], CacheFormat.Sections.AdditionalFiles,
			task.ProjectFilePath, duplicateItemReporter, resolver.ToPortable), compress: true);
		WriteItemSection(writer, CacheFormat.Sections.EmbeddedResources, task.EmbeddedResources, resolver,
			task.ProjectFilePath, duplicateItemReporter: null, required: false, EmitEmbeddedMetadata);
		WriteItemSection(writer, CacheFormat.Sections.ProjectReferences, task.ProjectReferences, resolver,
			task.ProjectFilePath, duplicateItemReporter, required: true, EmitProjectReferenceMetadata);

		WriteSection(writer, CacheFormat.Sections.Capabilities,
			(task.Capabilities ?? []).Where(capability => !ExcludedCapabilities.Contains(capability))
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.Order(StringComparer.OrdinalIgnoreCase));
	}

	public static void AtomicWrite(string outputPath, string content, string? tempDirectory = null)
		=> WriteAtomically(outputPath, content, false, tempDirectory);

	public static void AtomicWriteStreamed(string outputPath, Action<TextWriter> writeContent, string? tempDirectory = null)
	{
		using var writer = new StringWriter { NewLine = "\n" };
		writeContent(writer);
		WriteAtomically(outputPath, writer.ToString(), true, tempDirectory);
	}

	private static void WriteAtomically(string path, string candidate, bool preserveUnknownData, string? tempDirectory)
	{
		if (candidate.Contains('\r'))
			candidate = candidate.Replace("\r\n", "\n").Replace('\r', '\n');
		string generated = candidate;
		string? existing = null;
		try { existing = new UTF8Encoding(false).GetString(File.ReadAllBytes(path)); }
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

		// Remove at cache format 3.0; see src/ProjectData/cache-format.md.
		bool hadHash = existing?.StartsWith("hash=", StringComparison.Ordinal) == true;
		if (hadHash)
		{
			int newline = existing!.IndexOf('\n');
			existing = newline < 0 ? "" : existing[(newline + 1)..];
		}

		if (existing is not null)
		{
			if (preserveUnknownData)
				candidate = ForwardCompat.PreserveUnknownData(existing, candidate, CurrentMajorVersion, retainOlderVersion: true);
			if (hadHash && ReferenceEquals(candidate, existing))
				candidate = generated;
			if (!hadHash && existing == candidate)
			{
				return;
			}
		}

		string outputDirectory = Path.GetDirectoryName(path) ?? ".";
		Directory.CreateDirectory(outputDirectory);
		string tempDirectoryPath = ResolveTempDirectory(tempDirectory, outputDirectory);
		string tempPath = Path.Combine(tempDirectoryPath, Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
		try
		{
			File.WriteAllText(tempPath, candidate, new UTF8Encoding(false));
			File.Move(tempPath, path, overwrite: true);
		}
		finally
		{
			try { File.Delete(tempPath); } catch { }
		}
	}

	private static string ResolveTempDirectory(string? requested, string fallback)
	{
		if (string.IsNullOrEmpty(requested))
			return fallback;
		try
		{
			string full = Path.GetFullPath(requested);
			if (OperatingSystem.IsWindows()
				&& !string.Equals(Path.GetPathRoot(full), Path.GetPathRoot(Path.GetFullPath(fallback)), StringComparison.OrdinalIgnoreCase))
			{
				return fallback;
			}

			Directory.CreateDirectory(full);
			return full;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
		{
			return fallback;
		}
	}

	internal static bool IsFileArgument(string argument)
	{
		bool sourceFile = argument.TrimEnd().EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
			&& argument.IndexOfAny(Path.GetInvalidPathChars()) < 0
			&& Path.IsPathRooted(argument);
		bool portableSource = Path.GetExtension(argument).Equals(".cs", StringComparison.OrdinalIgnoreCase)
			&& (argument.StartsWith(PathSentinels.Path, StringComparison.OrdinalIgnoreCase)
				|| argument.StartsWith(PathSentinels.Nuget, StringComparison.OrdinalIgnoreCase)
				|| argument.StartsWith(PathSentinels.Dotnet, StringComparison.OrdinalIgnoreCase)
				|| argument.StartsWith(PathSentinels.NetSdk, StringComparison.OrdinalIgnoreCase));
		return argument.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/additionalfile:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/sourcelink:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/embed:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/resource:", StringComparison.OrdinalIgnoreCase)
			|| sourceFile
			|| portableSource
			|| (argument.Length > 0 && argument[0] is not ('/' or '-'));
	}

	internal static string NormalizeCommandLineArgument(string argument, string? targetFrameworkIdentifier)
	{
		if (!string.Equals(targetFrameworkIdentifier, ".NETCoreApp", StringComparison.OrdinalIgnoreCase))
			return argument;
		string? prefix = argument.StartsWith("/nowarn:", StringComparison.OrdinalIgnoreCase) ? argument[..8]
			: argument.StartsWith("-nowarn:", StringComparison.OrdinalIgnoreCase) ? argument[..8]
			: null;
		if (prefix is null)
			return argument;
		string warnings = argument[8..];
		if (warnings.Split(',', ';').Any(warning => warning.Trim().Equals(NetCoreAppIgnoredStrongNameWarning, StringComparison.OrdinalIgnoreCase)))
			return argument;
		return warnings.Length == 0 ? prefix + NetCoreAppIgnoredStrongNameWarning : argument + "," + NetCoreAppIgnoredStrongNameWarning;
	}

	internal static bool TryValidateNetFrameworkReferences(
		string projectFilePath,
		ITaskItem[]? sliceDimensions,
		ITaskItem[]? properties,
		ITaskItem[]? metadataReferences,
		out string unsupportedReason)
	{
		unsupportedReason = MissingNetFrameworkReferenceAssembliesReason;
		TargetFramework target = new(
			GetItemValue(sliceDimensions, ProjectProperties.TargetFramework)
				?? GetItemValue(properties, ProjectProperties.TargetFramework),
			GetItemValue(properties, ProjectProperties.TargetFrameworkIdentifier),
			GetItemValue(properties, ProjectProperties.TargetFrameworkVersion));
		if (!target.IsNetFramework)
		{
			unsupportedReason = "";
			return true;
		}

		if (metadataReferences is null or { Length: 0 })
			return false;

		CachePathResolver resolver = new(projectFilePath);
		bool found = false;
		foreach (ITaskItem? item in metadataReferences)
		{
			if (string.IsNullOrWhiteSpace(item?.ItemSpec))
				continue;
			string absolute = resolver.ToAbsolutePath(item.ItemSpec);
			if (TryExtractNetFrameworkReferenceAssembly(resolver.ToPortable(absolute), target) is not null)
			{
				found = true;
				if (!File.Exists(absolute))
					return false;
			}
			else if ((Path.GetFileName(item.ItemSpec).Equals("mscorlib.dll", StringComparison.OrdinalIgnoreCase)
				|| Path.GetFileName(item.ItemSpec).Equals("System.dll", StringComparison.OrdinalIgnoreCase)
				|| Path.GetFileName(item.ItemSpec).Equals("System.Core.dll", StringComparison.OrdinalIgnoreCase))
				&& !File.Exists(absolute))
				return false;
		}

		if (found)
			unsupportedReason = "";
		return found;
	}

	internal static List<KeyValuePair<string, ITaskItem>> PrepareMetadataRefs(
		ITaskItem[]? items,
		CachePathResolver resolver,
		SortedSet<string> frameworkPacks,
		TargetFramework targetFramework = default)
	{
		List<KeyValuePair<string, ITaskItem>> result = [];
		foreach (ITaskItem? item in items ?? [])
		{
			if (string.IsNullOrEmpty(item?.ItemSpec))
				continue;
			string path = resolver.ToPortable(item.ItemSpec);
			string? netFxPath = TryExtractNetFrameworkReferenceAssembly(path, targetFramework);
			if (netFxPath is not null)
				path = NetFxRefPrefix + netFxPath;
			string? pack = TryExtractRefPackName(path) ?? TryExtractNuGetRefPackName(item, path, targetFramework);
			if (pack is not null)
				frameworkPacks.Add(pack);
			else
				result.Add(new(path, item));
		}

		result.Sort(static (left, right) => ComparePaths(left.Key, right.Key));
		return result;
	}

	internal static List<string> PrepareAnalyzerRefs(
		ITaskItem[]? items,
		CachePathResolver resolver,
		SortedSet<string> frameworkPacks,
		SortedSet<string>? sdkAnalyzerPacks = null,
		ITaskItem[]? sdkKnownAnalyzerPacks = null,
		TargetFramework targetFramework = default,
		string projectFilePath = "",
		Action<ProjectDataDuplicateItemDiagnostic>? duplicateItemReporter = null,
		SortedSet<string>? frameworkAnalyzerReferences = null)
	{
		sdkAnalyzerPacks ??= new(StringComparer.OrdinalIgnoreCase);
		List<string> result = [];
		HashSet<string> seen = new(PathComparer);
		foreach (ITaskItem? item in items ?? [])
		{
			if (string.IsNullOrEmpty(item?.ItemSpec))
				continue;
			string path = resolver.ToPortable(item.ItemSpec);
			string? pack = TryExtractRefPackName(path) ?? TryExtractNuGetRefPackName(item, path, targetFramework);
			if (pack is not null)
			{
				frameworkPacks.Add(pack);
				frameworkAnalyzerReferences?.Add(pack + "/" + Path.GetFileName(path));
				continue;
			}

			pack = TryExtractSdkAnalyzerPackName(item, path, sdkKnownAnalyzerPacks, targetFramework);
			if (pack is not null)
			{
				sdkAnalyzerPacks.Add(pack);
				continue;
			}

			if (seen.Add(path))
				result.Add(path);
			else
				duplicateItemReporter?.Invoke(new(projectFilePath, CacheFormat.Sections.AnalyzerReferences, path));
		}

		result.Sort(ComparePaths);
		return result;
	}

	internal static SortedSet<string> BuildSdkAnalyzerConfigPolicy(ITaskItem[]? items, TargetFramework target)
	{
		SortedSet<string> result = new(StringComparer.OrdinalIgnoreCase);
		foreach (ITaskItem? item in items ?? [])
		{
			if (item?.ItemSpec.Equals("Microsoft.NET.Sdk", StringComparison.OrdinalIgnoreCase) != true
				|| item.GetMetadata("SkipGlobalAnalyzerConfigForPackage").Equals("true", StringComparison.OrdinalIgnoreCase))
			{
				continue;
			}

			if (item.GetMetadata("EnableNETAnalyzers").Equals("true", StringComparison.OrdinalIgnoreCase))
				result.Add(BuildPolicy(item, target, codeStyle: false));
			string language = item.GetMetadata("Language");
			if (item.GetMetadata("EnforceCodeStyleInBuild").Equals("true", StringComparison.OrdinalIgnoreCase)
				&& (language.Equals("C#", StringComparison.OrdinalIgnoreCase)
					|| language.Equals("CSharp", StringComparison.OrdinalIgnoreCase)
					|| language.Equals("cs", StringComparison.OrdinalIgnoreCase)))
			{
				result.Add(BuildPolicy(item, target, codeStyle: true, "cs"));
			}
		}

		return result;
	}

	internal static string? TryExtractRefPackName(string? path)
	{
		if (path is null || !path.StartsWith(DotNetPacksPrefix, StringComparison.OrdinalIgnoreCase))
			return null;
		string[] parts = path[DotNetPacksPrefix.Length..].Split('/', 3);
		return parts.Length == 3 && parts[0].EndsWith(".App.Ref", StringComparison.OrdinalIgnoreCase)
			? parts[0]
			: null;
	}

	internal static string? TryExtractNuGetRefPackName(ITaskItem item, string? path, TargetFramework target)
	{
		if (!TrySplitNuGetPath(path, out string packageId, out string packageVersion, out string relative))
			return null;
		bool isPackAsset = relative.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase)
			|| (!string.IsNullOrWhiteSpace(target.Alias)
				&& relative.StartsWith("ref/" + target.Alias + "/", StringComparison.OrdinalIgnoreCase))
			|| (!string.IsNullOrWhiteSpace(target.VersionString)
				&& relative.StartsWith("ref/net" + target.VersionString + "/", StringComparison.OrdinalIgnoreCase));
		string? canonical = packageId.ToLowerInvariant() switch
		{
			"microsoft.netcore.app.ref" => "Microsoft.NETCore.App.Ref",
			"microsoft.aspnetcore.app.ref" => "Microsoft.AspNetCore.App.Ref",
			"microsoft.windowsdesktop.app.ref" => "Microsoft.WindowsDesktop.App.Ref",
			_ => null,
		};
		if (!isPackAsset || canonical is null)
		{
			return null;
		}

		string metadataId = item.GetMetadata("NuGetPackageId");
		string metadataVersion = item.GetMetadata("NuGetPackageVersion");
		return (!string.IsNullOrWhiteSpace(metadataId) && !metadataId.Equals(packageId, StringComparison.OrdinalIgnoreCase))
			|| (!string.IsNullOrWhiteSpace(metadataVersion) && !metadataVersion.Equals(packageVersion, StringComparison.OrdinalIgnoreCase))
			? null
			: canonical;
	}

	internal static string? TryExtractSdkAnalyzerPackName(
		ITaskItem item,
		string? path,
		ITaskItem[]? sdkKnownAnalyzerPacks,
		TargetFramework target)
	{
		if (!TrySplitNuGetPath(path, out string packageId, out string packageVersion, out string relative)
			|| !relative.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		string metadataId = item.GetMetadata("NuGetPackageId");
		string metadataVersion = item.GetMetadata("NuGetPackageVersion");
		return metadataId.Equals(packageId, StringComparison.OrdinalIgnoreCase)
			&& metadataVersion.Equals(packageVersion, StringComparison.OrdinalIgnoreCase)
			&& IsSdkKnownAnalyzerPack(sdkKnownAnalyzerPacks, metadataId, target)
			? metadataId
			: null;
	}

	internal static string? TryExtractNetFrameworkReferenceAssembly(string? path, TargetFramework target)
	{
		if (path is null || string.IsNullOrWhiteSpace(target.VersionString))
			return null;
		if (path.StartsWith(NetFxRefPrefix, StringComparison.OrdinalIgnoreCase))
			return CanonicalNetFxPath(path[NetFxRefPrefix.Length..], target.VersionString);
		if (!TrySplitNuGetPath(path, out string packageId, out _, out string relative))
		{
			const string Marker = ".NETFramework/";
			int marker = path.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
			return marker < 0 ? null : CanonicalNetFxPath(path[(marker + Marker.Length)..], target.VersionString);
		}

		if (!(packageId.Equals("microsoft.netframework.referenceassemblies", StringComparison.OrdinalIgnoreCase)
				|| packageId.StartsWith("microsoft.netframework.referenceassemblies.net", StringComparison.OrdinalIgnoreCase))
			|| !relative.StartsWith("build/.NETFramework/", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		return CanonicalNetFxPath(relative["build/.NETFramework/".Length..], target.VersionString);
	}

	private static string? CanonicalNetFxPath(string relative, string targetVersion)
	{
		int slash = relative.IndexOf('/');
		bool sameVersion = Version.TryParse(relative[..Math.Max(0, slash)].TrimStart('v', 'V'), out Version? pathVersion)
			&& Version.TryParse(targetVersion.TrimStart('v', 'V'), out Version? target)
			&& (pathVersion.Major, Math.Max(0, pathVersion.Minor), Math.Max(0, pathVersion.Build))
				== (target.Major, Math.Max(0, target.Minor), Math.Max(0, target.Build));
		if (slash <= 0
			|| !sameVersion
			|| !relative.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
			|| relative.Contains('\\')
			|| relative.Contains("../", StringComparison.Ordinal)
			|| Path.GetFileName(relative).Contains("..", StringComparison.Ordinal))
		{
			return null;
		}

		return "v" + targetVersion + relative[slash..];
	}

	private static bool TrySplitNuGetPath(
		string? path,
		out string packageId,
		out string packageVersion,
		out string relative)
	{
		packageId = packageVersion = relative = "";
		if (path is null || !path.StartsWith(NuGetPrefix, StringComparison.OrdinalIgnoreCase))
			return false;
		string[] parts = path[NuGetPrefix.Length..].Split('/', 3);
		if (parts.Length != 3 || parts.Any(static part => part.Length == 0))
			return false;
		(packageId, packageVersion, relative) = (parts[0], parts[1], parts[2]);
		return true;
	}

	private static bool IsSdkKnownAnalyzerPack(ITaskItem[]? items, string packageId, TargetFramework target)
	{
		foreach (ITaskItem? item in items ?? [])
		{
			string id = item?.GetMetadata("PackageId") ?? "";
			if (string.IsNullOrWhiteSpace(id))
				id = item?.ItemSpec ?? "";
			if (!id.Equals(packageId, StringComparison.OrdinalIgnoreCase))
				continue;
			string framework = item!.GetMetadata(ProjectProperties.TargetFramework);
			ReadOnlySpan<char> frameworkVersion = framework.AsSpan();
			frameworkVersion = frameworkVersion.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase)
				? frameworkVersion["netcoreapp".Length..]
				: frameworkVersion.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? frameworkVersion["net".Length..] : [];
			int versionEnd = frameworkVersion.IndexOfAnyExceptInRange('0', '9');
			if (versionEnd < 0) versionEnd = frameworkVersion.Length;
			bool sameMajor = target.Version is not null
				&& int.TryParse(frameworkVersion[..versionEnd], out int major)
				&& major == target.Version.Major;
			if (string.IsNullOrWhiteSpace(framework)
				|| string.IsNullOrWhiteSpace(target.Alias)
				|| framework.Equals(target.Alias, StringComparison.OrdinalIgnoreCase)
				|| sameMajor)
			{
				return true;
			}
		}

		return false;
	}

	private static string BuildPolicy(ITaskItem item, TargetFramework target, bool codeStyle, string? language = null)
	{
		string analysisLevel = item.GetMetadata("AnalysisLevel");
		string effectiveLevel = item.GetMetadata("EffectiveAnalysisLevel");
		string canonicalLevel = CanonicalizeAnalysisLevel(analysisLevel, effectiveLevel, target, out string parsedSuffix);
		string suffix = item.GetMetadata("AnalysisLevelSuffix");
		string canonicalSuffix = SplitAnalysisLevel(canonicalLevel).Suffix;
		string effectiveSuffix = string.IsNullOrWhiteSpace(suffix) ? parsedSuffix : suffix;
		StringBuilder builder = new(codeStyle ? "Microsoft.NET.Sdk/codestyle/" + language : "Microsoft.NET.Sdk/analyzers");
		AppendPolicyValue(builder, "AnalysisLevel", canonicalLevel);
		AppendPolicyValue(builder, "AnalysisMode", item.GetMetadata("AnalysisMode"));
		if (!codeStyle && !StringEquals(effectiveSuffix, canonicalSuffix))
			AppendPolicyValue(builder, "AnalysisLevelSuffix", effectiveSuffix);

		if (codeStyle)
		{
			string styleLevel = item.GetMetadata("AnalysisLevelStyle");
			string styleMode = item.GetMetadata("AnalysisModeStyle");
			if (!StringEquals(styleLevel, analysisLevel)) AppendPolicyValue(builder, "AnalysisLevelStyle", styleLevel);
			if (!StringEquals(styleMode, item.GetMetadata("AnalysisMode"))) AppendPolicyValue(builder, "AnalysisModeStyle", styleMode);
			if (!StringEquals(effectiveSuffix, canonicalSuffix)) AppendPolicyValue(builder, "AnalysisLevelSuffix", effectiveSuffix);
			string parsedStyleSuffix = SplitAnalysisLevel(
				string.IsNullOrWhiteSpace(styleLevel) ? analysisLevel : styleLevel).Suffix;
			string styleSuffix = item.GetMetadata("AnalysisLevelSuffixStyle");
			string fallback = string.IsNullOrWhiteSpace(styleLevel) ? effectiveSuffix : parsedSuffix;
			if (!StringEquals(styleSuffix, parsedStyleSuffix) && !StringEquals(styleSuffix, fallback))
				AppendPolicyValue(builder, "AnalysisLevelSuffixStyle", styleSuffix);
		}
		else
		{
			string rulesVersion = item.GetMetadata("MicrosoftCodeAnalysisNetAnalyzersRulesVersion");
			while (effectiveLevel.EndsWith(".0", StringComparison.Ordinal))
				effectiveLevel = effectiveLevel[..^2];
			if (!StringEquals(rulesVersion, effectiveLevel))
				AppendPolicyValue(builder, "MicrosoftCodeAnalysisNetAnalyzersRulesVersion", rulesVersion);
			string warningsAsErrors = item.GetMetadata("CodeAnalysisTreatWarningsAsErrors");
			AppendPolicyValue(builder, "CodeAnalysisTreatWarningsAsErrors", warningsAsErrors);
			string effectiveWarnings = item.GetMetadata("EffectiveCodeAnalysisTreatWarningsAsErrors");
			if (!StringEquals(effectiveWarnings, warningsAsErrors))
				AppendPolicyValue(builder, "EffectiveCodeAnalysisTreatWarningsAsErrors", effectiveWarnings);
		}

		return builder.ToString();
	}

	private static string CanonicalizeAnalysisLevel(
		string analysisLevel,
		string effectiveAnalysisLevel,
		TargetFramework target,
		out string suffix)
	{
		(string prefix, string parsedSuffix) = SplitAnalysisLevel(analysisLevel);
		suffix = parsedSuffix;
		string core = string.IsNullOrWhiteSpace(prefix) ? analysisLevel : prefix;
		if (string.IsNullOrWhiteSpace(core))
			return "";
		if (target.Version is null)
			return analysisLevel;
		if (target.IsNetFramework)
			return core.Equals("latest", StringComparison.OrdinalIgnoreCase)
				&& (string.IsNullOrWhiteSpace(effectiveAnalysisLevel)
					|| effectiveAnalysisLevel.Equals("latest", StringComparison.OrdinalIgnoreCase)) ? "" : analysisLevel;
		if (core.Equals("latest", StringComparison.OrdinalIgnoreCase))
			return string.IsNullOrWhiteSpace(effectiveAnalysisLevel)
				|| effectiveAnalysisLevel.Equals("latest", StringComparison.OrdinalIgnoreCase)
				|| VersionGreaterThanOrEquals(effectiveAnalysisLevel, target.Version) ? "" : analysisLevel;
		return VersionEquals(core, target.Version) ? "" : analysisLevel;
	}

	internal static string CanonicalizeSdkAnalyzerConfigPolicyLine(
		string line,
		string? targetFrameworkIdentifier,
		string? targetFrameworkVersion)
	{
		if (!line.StartsWith("Microsoft.NET.Sdk/analyzers", StringComparison.OrdinalIgnoreCase)
			&& !line.StartsWith("Microsoft.NET.Sdk/codestyle/", StringComparison.OrdinalIgnoreCase))
		{
			return line;
		}

		List<string> parts = [.. line.Split('|')];
		int index = parts.FindIndex(1, part => part.StartsWith("AnalysisLevel=", StringComparison.OrdinalIgnoreCase));
		if (index < 0)
			return line;
		string level = parts[index]["AnalysisLevel=".Length..];
		string canonical = CanonicalizeAnalysisLevel(
			level, "", new(null, targetFrameworkIdentifier, targetFrameworkVersion), out string suffix);
		if (StringEquals(level, canonical))
			return line;
		if (string.IsNullOrWhiteSpace(canonical))
			parts.RemoveAt(index);
		else
			parts[index] = "AnalysisLevel=" + EscapePolicyValue(canonical);
		if (!string.IsNullOrWhiteSpace(suffix)
			&& !parts.Any(part => part.StartsWith("AnalysisLevelSuffix=", StringComparison.OrdinalIgnoreCase)))
		{
			parts.Add("AnalysisLevelSuffix=" + EscapePolicyValue(suffix));
		}

		return string.Join('|', parts);
	}

	private static void AppendPolicyValue(StringBuilder builder, string name, string value)
	{
		if (string.IsNullOrWhiteSpace(value) || value == "*Undefined*")
			return;
		builder.Append('|').Append(name).Append('=').Append(EscapePolicyValue(value.Trim()));
	}

	private static string EscapePolicyValue(string value)
		=> value.Replace("%", "%25").Replace("|", "%7C").Replace("=", "%3D").Replace("\r", "").Replace("\n", "");

	private static (string Prefix, string Suffix) SplitAnalysisLevel(string value)
	{
		int separator = value.IndexOf('-');
		return separator <= 0 || separator == value.Length - 1
			? ("", "")
			: (value[..separator], value[(separator + 1)..]);
	}

	private static bool VersionEquals(string value, Version version)
		=> Version.TryParse(value, out Version? parsed)
			? parsed.Major == version.Major && Math.Max(0, parsed.Minor) == version.Minor
			: int.TryParse(value, out int major) && major == version.Major && version.Minor == 0;

	private static bool VersionGreaterThanOrEquals(string value, Version version)
		=> Version.TryParse(value, out Version? parsed)
			? parsed.Major > version.Major || (parsed.Major == version.Major && Math.Max(0, parsed.Minor) >= version.Minor)
			: int.TryParse(value, out int major) && major >= version.Major && version.Minor == 0;

	private static bool StringEquals(string? left, string? right)
		=> (left ?? "").Equals(right ?? "", StringComparison.OrdinalIgnoreCase);

	internal readonly struct TargetFramework
	{
		public readonly string? Alias;
		public readonly string? Identifier;
		public readonly string? VersionString;
		public readonly Version? Version;

		public bool IsNetFramework => string.Equals(this.Identifier, ".NETFramework", StringComparison.OrdinalIgnoreCase);

		public TargetFramework(string? alias, string? identifier, string? version)
		{
			this.Alias = alias;
			this.Identifier = identifier;
			this.VersionString = string.IsNullOrWhiteSpace(version) ? null : version.TrimStart('v', 'V');
			this.Version = Version.TryParse(this.VersionString, out Version? parsed) ? parsed : null;
		}
	}

	private static string? GetItemValue(ITaskItem[]? items, string name)
	{
		foreach (ITaskItem? item in items ?? [])
		{
			if (item?.ItemSpec.Equals(name, StringComparison.OrdinalIgnoreCase) == true)
			{
				string value = item.GetMetadata("Value");
				return string.IsNullOrWhiteSpace(value) ? null : value;
			}
		}

		return null;
	}

	internal static void WriteSection(
		TextWriter writer,
		string section,
		IEnumerable<string> values,
		bool required = false,
		bool compress = false)
	{
		List<string> list = values.ToList();
		if (!required && list.Count == 0)
			return;
		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(section));
		if (compress)
			EmitCompressed(writer, list, 0);
		else
			foreach (string value in list)
				writer.WriteLine(value);
	}

	private static List<string> PreparePaths(
		IEnumerable<string?> paths,
		string section,
		string projectFilePath,
		Action<ProjectDataDuplicateItemDiagnostic>? reporter,
		Func<string, string>? convert = null)
	{
		List<string> result = [];
		HashSet<string> seen = new(PathComparer);
		foreach (string? item in paths)
		{
			if (string.IsNullOrEmpty(item))
				continue;
			string path = convert?.Invoke(item) ?? item;
			if (seen.Add(path))
				result.Add(path);
			else
				reporter?.Invoke(new(projectFilePath, section, path));
		}

		result.Sort(ComparePaths);
		return result;
	}

	private static void WriteItemSection(
		TextWriter writer,
		string section,
		ITaskItem[]? items,
		CachePathResolver resolver,
		string projectFilePath,
		Action<ProjectDataDuplicateItemDiagnostic>? duplicateItemReporter,
		bool required,
		Action<TextWriter, int, ITaskItem> emitMetadata,
		bool skipIfAllItemsInvalid = false)
	{
		Dictionary<string, ITaskItem> lookup = new(PathComparer);
		foreach (ITaskItem? item in items ?? [])
		{
			if (string.IsNullOrEmpty(item?.ItemSpec))
				continue;
			string path = resolver.ToPortable(item.ItemSpec);
			if (!lookup.TryAdd(path, item))
				duplicateItemReporter?.Invoke(new(projectFilePath, section, path));
		}

		List<string> paths = [.. lookup.Keys];
		paths.Sort(ComparePaths);
		if ((!required || skipIfAllItemsInvalid && items is { Length: > 0 }) && paths.Count == 0)
			return;
		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(section));
		EmitCompressed(writer, paths, 0, lookup, emitMetadata);
	}

	private static void WriteMetadataSection(TextWriter writer, List<KeyValuePair<string, ITaskItem>> items)
	{
		Dictionary<string, ITaskItem> lookup = new(PathComparer);
		foreach (var item in items)
			lookup.TryAdd(item.Key, item.Value);

		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(CacheFormat.Sections.MetadataReferences));
		EmitCompressed(writer, lookup.Keys, 0, lookup, EmitMetadataReferenceMetadata);
	}

	internal static void EmitCompressed(
		TextWriter writer,
		IEnumerable<string> paths,
		int indent,
		Dictionary<string, ITaskItem>? lookup = null,
		Action<TextWriter, int, ITaskItem>? emitMetadata = null)
	{
		Trie root = new();
		foreach (string path in paths)
		{
			if (string.IsNullOrEmpty(path))
				continue;
			string[] parts = path.Split('/');
			int leadingSlashes = path.AsSpan().IndexOfAnyExcept('/');
			if (leadingSlashes > 0 && leadingSlashes < parts.Length && parts[leadingSlashes].Length > 0)
				parts[leadingSlashes] = path[..leadingSlashes] + parts[leadingSlashes];
			Trie node = root;
			for (int i = 0; i < parts.Length; i++)
			{
				if (parts[i].Length == 0)
					continue;
				if (i == parts.Length - 1)
					node.Files.Add(new(parts[i], path));
				else
				{
					if (!node.Directories.TryGetValue(parts[i], out Trie? child))
						node.Directories[parts[i]] = child = new();
					node = child;
				}
			}
		}

		EmitTrie(root, indent);
		void EmitTrie(Trie node, int depth)
		{
			List<(string Name, Trie? Directory, (string Name, string Path)? File)> directories = [];
			foreach (var pair in node.Directories)
			{
				string name = pair.Key;
				Trie target = pair.Value;
				while (target.Files.Count == 0 && target.Directories.Count == 1)
				{
					var only = target.Directories.First();
					name += "/" + only.Key;
					target = only.Value;
				}

				if (target.Files.Count == 1 && target.Directories.Count == 0)
					directories.Add(new(name + "/" + target.Files[0].Name, null, target.Files[0]));
				else
					directories.Add(new(name, target, null));
			}

			directories.Sort(static (left, right) => ComparePaths(left.Name, right.Name));
			node.Files.Sort(static (left, right) => ComparePaths(left.Name, right.Name));

			foreach (var entry in directories)
			{
				writer.Write(new string(' ', depth));
				if (entry.Directory is not null)
				{
					writer.WriteLine(entry.Name + "/");
					EmitTrie(entry.Directory, depth + 1);
				}
				else
				{
					writer.WriteLine(entry.Name);
					EmitMetadata(entry.File!.Value, depth + 1);
				}
			}

			foreach (var file in node.Files)
			{
				writer.Write(new string(' ', depth));
				writer.WriteLine(file.Name);
				EmitMetadata(file, depth + 1);
			}
		}

		void EmitMetadata((string Name, string Path) leaf, int depth)
		{
			if (lookup?.TryGetValue(leaf.Path, out ITaskItem? item) == true)
				emitMetadata!(writer, depth, item);
		}
	}

	private static void EmitSourceMetadata(TextWriter writer, int indent, ITaskItem item)
		=> WriteMetadata(writer, indent, "@link=", item.GetMetadata(ProjectItems.Compile.Link).Replace('\\', '/'));

	private static void EmitProjectReferenceMetadata(TextWriter writer, int indent, ITaskItem item)
		=> WriteMetadata(
			writer,
			indent,
			"@ReferenceOutputAssembly=",
			item.GetMetadata(ProjectItems.ProjectReference.ReferenceOutputAssembly)
				.Equals("false", StringComparison.OrdinalIgnoreCase) ? "false" : "");

	private static void EmitEmbeddedMetadata(TextWriter writer, int indent, ITaskItem item)
	{
		foreach (string name in ProjectItems.MetadataByItemType[ProjectItems.EmbeddedResource.ItemType])
			WriteMetadata(writer, indent, "@" + name + "=", item.GetMetadata(name));
	}

	private static void EmitMetadataReferenceMetadata(TextWriter writer, int indent, ITaskItem item)
	{
		string aliases = item.GetMetadata("Aliases");
		if (!string.IsNullOrEmpty(aliases) && aliases != "global")
			WriteMetadata(writer, indent, "@aliases=", aliases);
		if (item.GetMetadata("EmbedInteropTypes").Equals("true", StringComparison.OrdinalIgnoreCase))
			WriteMetadata(writer, indent, "@embedInteropTypes", "");
	}

	private static void WriteMetadata(TextWriter writer, int indent, string name, string value)
	{
		if (string.IsNullOrEmpty(value) && name.EndsWith('='))
			return;
		writer.Write(new string(' ', indent));
		writer.WriteLine(name + value);
	}

	private static int ComparePaths(string? left, string? right)
	{
		int result = StringComparer.OrdinalIgnoreCase.Compare(left, right);
		return result != 0 ? result : StringComparer.Ordinal.Compare(left, right);
	}

	private static List<KeyValuePair<string, string>> ToSortedKvps(ITaskItem[]? items)
		=> (items ?? [])
			.Where(static item => item is not null)
			.Select(static item => new KeyValuePair<string, string>(item.ItemSpec ?? "", item.GetMetadata("Value") ?? ""))
			.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
			.ToList();

	private sealed class Trie
	{
		public readonly SortedDictionary<string, Trie> Directories = new(PathComparer);
		public readonly List<(string Name, string Path)> Files = [];
	}
}

internal readonly record struct ProjectDataDuplicateItemDiagnostic(string ProjectFilePath, string Section, string ItemSpec);

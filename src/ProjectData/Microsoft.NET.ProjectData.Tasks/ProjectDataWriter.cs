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
	private const string NewLine = "\n";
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
	private static readonly FrozenSet<string> RequiredProperties =
		ProjectProperties.Required.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
	private static readonly int CurrentMajorVersion =
		ForwardCompat.TryParseVersion(CacheFormat.VersionHeader, out int major, out _) ? major : throw new InvalidOperationException();
	internal static readonly UTF8Encoding Utf8NoBom = new(false);

	public static string BuildContent(
		string projectFilePath, bool writeHeader, bool isPrimary, bool lastDtbSucceeded,
		ITaskItem[]? sliceDimensions, ITaskItem[]? properties, string[]? commandLineArguments,
		ITaskItem[]? sourceFiles, ITaskItem[]? metadataReferences, ITaskItem[]? analyzerReferences,
		string[]? analyzerConfigFiles, string[]? additionalFiles, ITaskItem[]? embeddedResources = null,
		ITaskItem[]? projectReferences = null, string[]? capabilities = null,
		ITaskItem[]? sdkKnownAnalyzerPacks = null, ITaskItem[]? sdkAnalyzerConfigPolicy = null,
		Action<ProjectDataDuplicateItemDiagnostic>? duplicateItemReporter = null)
	{
		using var writer = new StringWriter { NewLine = NewLine };
		WriteContent(writer, new Inputs(
			projectFilePath, writeHeader, isPrimary, lastDtbSucceeded, sliceDimensions, properties,
			commandLineArguments, sourceFiles, metadataReferences, analyzerReferences, analyzerConfigFiles,
			additionalFiles, embeddedResources, projectReferences, capabilities, sdkKnownAnalyzerPacks,
			sdkAnalyzerConfigPolicy, duplicateItemReporter));
		return writer.ToString();
	}

	internal static void WriteContent(TextWriter writer, WriteProjectDataSliceTask task)
		=> WriteContent(writer, new Inputs(
			task.ProjectFilePath, task.WriteHeader, task.IsPrimary, task.LastDtbSucceeded,
			task.SliceDimensions, task.Properties, task.CommandLineArguments, task.SourceFiles,
			task.MetadataReferences, task.AnalyzerReferences, task.AnalyzerConfigFiles,
			task.AdditionalFiles, task.EmbeddedResources, task.ProjectReferences, task.Capabilities,
			task.SdkKnownAnalyzerPacks, task.SdkAnalyzerConfigPolicy, task.ReportDuplicateItem));

	private static void WriteContent(TextWriter writer, Inputs input)
	{
		CachePathResolver resolver = new(input.ProjectFilePath);
		if (input.WriteHeader)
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
		writer.WriteLine(CacheFormat.ProjectHeaderPrefix + resolver.ToPortable(input.ProjectFilePath));
		writer.WriteLine(CacheFormat.LanguagePrefix + "C#");
		if (input.IsPrimary) writer.WriteLine(CacheFormat.PrimaryMarker);
		if (input.LastDtbSucceeded) writer.WriteLine(CacheFormat.LastDtbSucceededMarker);
		List<KeyValuePair<string, string>> dimensions = ToSortedKvps(input.SliceDimensions);
		WriteValues(writer, CacheFormat.Sections.SliceDimensions, dimensions.Select(static pair => pair.Key + "=" + pair.Value));
		List<string> properties = [];
		foreach (var pair in ToSortedKvps(input.Properties))
		{
			string value = pair.Value ?? "";
			if (value != "*Undefined*"
				&& !pair.Key.Equals(ProjectProperties.SolutionPath, StringComparison.OrdinalIgnoreCase)
				&& (!string.IsNullOrWhiteSpace(value) || RequiredProperties.Contains(pair.Key)))
			{
				properties.Add(pair.Key + "=" + resolver.MakePortable(value));
			}
		}

		WriteValues(writer, CacheFormat.Sections.Properties, properties);
		TargetFramework target = new(
			GetItemValue(input.SliceDimensions, ProjectProperties.TargetFramework)
				?? GetItemValue(input.Properties, ProjectProperties.TargetFramework),
			GetItemValue(input.Properties, ProjectProperties.TargetFrameworkIdentifier),
			GetItemValue(input.Properties, ProjectProperties.TargetFrameworkVersion));
		List<string> arguments = [];
		foreach (string? argument in input.CommandLineArguments ?? [])
		{
			if (argument is null
				|| IsFileArgument(argument)
				|| IsMachineSpecificArgument(argument)
				|| IsPlatformArgument(argument)
				|| ShouldSkipCommandLineArgument(argument, target.Identifier))
			{
				continue;
			}

			string normalized = NormalizeCommandLineArgument(argument, target.Identifier);
			if (!string.IsNullOrEmpty(normalized))
				arguments.Add(resolver.MakePortable(normalized));
		}

		WriteValues(writer, CacheFormat.Sections.CommandLineArguments, arguments, required: true);
		SortedSet<string> frameworkPacks = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> frameworkAnalyzers = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> sdkAnalyzerPacks = new(StringComparer.OrdinalIgnoreCase);
		SortedSet<string> policies = BuildSdkAnalyzerConfigPolicy(input.SdkAnalyzerConfigPolicy, target);
		List<KeyValuePair<string, ITaskItem>> metadata = PrepareMetadataRefs(
			input.MetadataReferences, resolver, frameworkPacks, target);
		List<string> analyzers = PrepareAnalyzerRefs(
			input.AnalyzerReferences, resolver, frameworkPacks, sdkAnalyzerPacks,
			input.SdkKnownAnalyzerPacks, target, input.ProjectFilePath,
			input.DuplicateItemReporter, frameworkAnalyzers);
		List<string> analyzerConfigs = DistinctPaths(
			AnalyzerConfigFileFilter.Prepare(
				input.AnalyzerConfigFiles, resolver, input.SourceFiles, policies.Count > 0),
			CacheFormat.Sections.AnalyzerConfigFiles, input.ProjectFilePath, input.DuplicateItemReporter);

		WriteItemSection(writer, CacheFormat.Sections.SourceFiles, input.SourceFiles, resolver,
			input.ProjectFilePath, input.DuplicateItemReporter, required: true, EmitSourceMetadata,
			skipIfAllItemsInvalid: true);
		WriteValues(writer, CacheFormat.Sections.FrameworkPacks, frameworkPacks);
		if (frameworkPacks.Count > 0)
		{
			IEnumerable<string> fingerprints = FrameworkAnalyzerSelection.GetFingerprintLines(
				FrameworkAnalyzerSelection.GetInterceptorsNamespaces(arguments), frameworkPacks);
			WriteValues(writer, CacheFormat.Sections.FrameworkAnalyzerReferences, fingerprints.Concat(frameworkAnalyzers), required: true);
		}

		WriteMetadataSection(writer, metadata);
		WriteValues(writer, CacheFormat.Sections.SdkAnalyzerPacks, sdkAnalyzerPacks);
		WritePaths(writer, CacheFormat.Sections.AnalyzerReferences, analyzers, required: true);
		WriteValues(writer, CacheFormat.Sections.SdkAnalyzerConfigPolicy, policies);
		WritePaths(writer, CacheFormat.Sections.AnalyzerConfigFiles, analyzerConfigs);
		WritePaths(writer, CacheFormat.Sections.AdditionalFiles, PreparePaths(
			input.AdditionalFiles, resolver, CacheFormat.Sections.AdditionalFiles,
			input.ProjectFilePath, input.DuplicateItemReporter));
		WriteItemSection(writer, CacheFormat.Sections.EmbeddedResources, input.EmbeddedResources, resolver,
			input.ProjectFilePath, duplicateItemReporter: null, required: false, EmitEmbeddedMetadata);
		WriteItemSection(writer, CacheFormat.Sections.ProjectReferences, input.ProjectReferences, resolver,
			input.ProjectFilePath, input.DuplicateItemReporter, required: true, EmitProjectReferenceMetadata);

		if (input.Capabilities is not null)
		{
			WriteValues(writer, CacheFormat.Sections.Capabilities,
				input.Capabilities.Where(capability => !ExcludedCapabilities.Contains(capability))
					.Distinct(StringComparer.OrdinalIgnoreCase)
					.Order(StringComparer.OrdinalIgnoreCase));
		}
	}

	public static void AtomicWrite(string outputPath, string content, string? tempDirectory = null)
		=> WriteAtomically(outputPath, NormalizeLineEndings(content), false, tempDirectory);

	public static void AtomicWriteStreamed(string outputPath, Action<TextWriter> writeContent, string? tempDirectory = null)
	{
		using var writer = new StringWriter { NewLine = NewLine };
		writeContent(writer);
		WriteAtomically(outputPath, NormalizeLineEndings(writer.ToString()), true, tempDirectory);
	}

	private static void WriteAtomically(string path, string candidate, bool preserveUnknownData, string? tempDirectory)
	{
		string? existing = null;
		try { existing = Utf8NoBom.GetString(File.ReadAllBytes(path)); }
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { }

		bool hadHash = existing?.StartsWith("hash=", StringComparison.Ordinal) == true;
		if (hadHash)
		{
			int newline = existing!.IndexOf('\n');
			existing = newline < 0 ? "" : existing[(newline + 1)..];
		}

		if (existing is not null)
		{
			if (preserveUnknownData)
				candidate = ForwardCompat.PreserveUnknownData(existing, candidate, CurrentMajorVersion);
			if (!hadHash && (existing == candidate
				|| (preserveUnknownData && ForwardCompat.MatchesExceptForOlderMinorVersion(existing, candidate, CurrentMajorVersion))))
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
			File.WriteAllText(tempPath, candidate, Utf8NoBom);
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

	private static string NormalizeLineEndings(string text)
		=> text.Contains('\r') ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

	internal static bool IsFileArgument(string argument)
		=> argument.StartsWith("/reference:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/analyzer:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/analyzerconfig:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/additionalfile:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/sourcelink:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/embed:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("/resource:", StringComparison.OrdinalIgnoreCase)
			|| IsRootedSourceFileArgument(argument)
			|| IsPortableSourceFileArgument(argument)
			|| (argument.Length > 0 && argument[0] is not ('/' or '-'));

	internal static bool IsMachineSpecificArgument(string argument)
		=> argument.StartsWith("/preferreduilang:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("-preferreduilang:", StringComparison.OrdinalIgnoreCase);

	internal static bool IsPlatformArgument(string argument)
		=> argument.StartsWith("/platform:", StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith("-platform:", StringComparison.OrdinalIgnoreCase);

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

	internal static bool ShouldSkipCommandLineArgument(string argument, string? targetFrameworkIdentifier)
		=> string.Equals(targetFrameworkIdentifier, ".NETFramework", StringComparison.OrdinalIgnoreCase)
			&& IsPlatformArgument(argument);

	internal static bool TryValidateNetFrameworkReferences(
		string projectFilePath,
		ITaskItem[]? sliceDimensions,
		ITaskItem[]? properties,
		ITaskItem[]? metadataReferences,
		out string unsupportedReason)
	{
		unsupportedReason = "";
		TargetFramework target = new(
			GetItemValue(sliceDimensions, ProjectProperties.TargetFramework)
				?? GetItemValue(properties, ProjectProperties.TargetFramework),
			GetItemValue(properties, ProjectProperties.TargetFrameworkIdentifier),
			GetItemValue(properties, ProjectProperties.TargetFrameworkVersion));
		if (!target.IsNetFramework)
			return true;
		if (metadataReferences is null or { Length: 0 })
		{
			unsupportedReason = MissingNetFrameworkReferenceAssembliesReason;
			return false;
		}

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
				{
					unsupportedReason = MissingNetFrameworkReferenceAssembliesReason;
					return false;
				}
			}
			else if (IsNetFrameworkCoreAssemblyName(Path.GetFileName(item.ItemSpec)) && !File.Exists(absolute))
			{
				unsupportedReason = MissingNetFrameworkReferenceAssembliesReason;
				return false;
			}
		}

		if (!found)
			unsupportedReason = MissingNetFrameworkReferenceAssembliesReason;
		return found;
	}

	private static bool IsRootedSourceFileArgument(string argument)
		=> argument.TrimEnd().EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
			&& argument.IndexOfAny(Path.GetInvalidPathChars()) < 0
			&& Path.IsPathRooted(argument);

	private static bool IsPortableSourceFileArgument(string argument)
		=> (argument.StartsWith(PathSentinels.Path, StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith(PathSentinels.Nuget, StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith(PathSentinels.Dotnet, StringComparison.OrdinalIgnoreCase)
			|| argument.StartsWith(PathSentinels.NetSdk, StringComparison.OrdinalIgnoreCase))
			&& Path.GetExtension(argument).Equals(".cs", StringComparison.OrdinalIgnoreCase);

	internal static List<KeyValuePair<string, ITaskItem>> PrepareMetadataRefs(
		ITaskItem[]? items, CachePathResolver resolver, SortedSet<string> frameworkPacks)
		=> PrepareMetadataRefs(items, resolver, frameworkPacks, default);

	internal static List<KeyValuePair<string, ITaskItem>> PrepareMetadataRefs(
		ITaskItem[]? items,
		CachePathResolver resolver,
		SortedSet<string> frameworkPacks,
		TargetFramework targetFramework)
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
		ITaskItem[]? items, CachePathResolver resolver, SortedSet<string> frameworkPacks)
		=> PrepareAnalyzerRefs(items, resolver, frameworkPacks, default);

	internal static List<string> PrepareAnalyzerRefs(
		ITaskItem[]? items,
		CachePathResolver resolver,
		SortedSet<string> frameworkPacks,
		TargetFramework targetFramework)
		=> PrepareAnalyzerRefs(items, resolver, frameworkPacks, new(StringComparer.OrdinalIgnoreCase), null, targetFramework);

	internal static List<string> PrepareAnalyzerRefs(
		ITaskItem[]? items,
		CachePathResolver resolver,
		SortedSet<string> frameworkPacks,
		SortedSet<string> sdkAnalyzerPacks,
		ITaskItem[]? sdkKnownAnalyzerPacks,
		TargetFramework targetFramework,
		string projectFilePath = "",
		Action<ProjectDataDuplicateItemDiagnostic>? duplicateItemReporter = null,
		SortedSet<string>? frameworkAnalyzerReferences = null)
	{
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

			AddDistinctPath(result, seen, path, CacheFormat.Sections.AnalyzerReferences, projectFilePath, duplicateItemReporter);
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
				|| IsTrue(item.GetMetadata("SkipGlobalAnalyzerConfigForPackage")))
			{
				continue;
			}

			if (IsTrue(item.GetMetadata("EnableNETAnalyzers")))
				result.Add(BuildPolicy(item, target, codeStyle: false));
			if (IsTrue(item.GetMetadata("EnforceCodeStyleInBuild"))
				&& TryGetSdkCodeStyleLanguageSegment(item.GetMetadata("Language")) is string language)
			{
				result.Add(BuildPolicy(item, target, codeStyle: true, language));
			}
		}

		return result;
	}

	internal static void WriteFrameworkPacksSection(StringBuilder builder, SortedSet<string> packs)
	{
		using var writer = new StringWriter(builder);
		WriteValues(writer, CacheFormat.Sections.FrameworkPacks, packs);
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
		if (!TrySplitNuGetPath(path, out string packageId, out string packageVersion, out string relative)
			|| !IsNuGetRefPackAssetPath(relative, target)
			|| TryGetKnownNuGetFrameworkPackPackageId(packageId) is not string canonical)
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
			return TryExtractNetFrameworkReferenceAssemblyFromFrameworkRootPath(path, target.VersionString);
		if (!IsNetFrameworkReferenceAssembliesPackage(packageId)
			|| !relative.StartsWith("build/.NETFramework/", StringComparison.OrdinalIgnoreCase))
		{
			return null;
		}

		return CanonicalNetFxPath(relative["build/.NETFramework/".Length..], target.VersionString);
	}

	private static string? CanonicalNetFxPath(string relative, string targetVersion)
	{
		int slash = relative.IndexOf('/');
		if (slash <= 0
			|| !IsSameNetFrameworkVersion(relative[..slash], targetVersion)
			|| !IsNetFrameworkReferenceAssemblyPath(relative))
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

	private static bool IsNuGetRefPackAssetPath(string path, TargetFramework target)
		=> (!string.IsNullOrWhiteSpace(target.Alias)
				&& path.StartsWith("ref/" + target.Alias + "/", StringComparison.OrdinalIgnoreCase))
			|| (!string.IsNullOrWhiteSpace(target.VersionString)
				&& path.StartsWith("ref/net" + target.VersionString + "/", StringComparison.OrdinalIgnoreCase))
			|| path.StartsWith("analyzers/", StringComparison.OrdinalIgnoreCase);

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
			if (string.IsNullOrWhiteSpace(framework)
				|| string.IsNullOrWhiteSpace(target.Alias)
				|| framework.Equals(target.Alias, StringComparison.OrdinalIgnoreCase)
				|| IsSameMajorVersion(framework, target.Version))
			{
				return true;
			}
		}

		return false;
	}

	private static bool IsSameMajorVersion(string framework, Version? version)
	{
		if (version is null)
			return false;
		ReadOnlySpan<char> value = framework.AsSpan();
		value = value.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase) ? value["netcoreapp".Length..]
			: value.StartsWith("net", StringComparison.OrdinalIgnoreCase) ? value["net".Length..]
			: [];
		int end = value.IndexOfAnyExceptInRange('0', '9');
		if (end < 0) end = value.Length;
		return int.TryParse(value[..end], out int major) && major == version.Major;
	}

	private static bool IsNetFrameworkCoreAssemblyName(string? name)
		=> string.Equals(name, "mscorlib.dll", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(name, "System.dll", StringComparison.OrdinalIgnoreCase)
			|| string.Equals(name, "System.Core.dll", StringComparison.OrdinalIgnoreCase);

	private static bool IsNetFrameworkReferenceAssembliesPackage(string packageId)
		=> packageId.Equals("microsoft.netframework.referenceassemblies", StringComparison.OrdinalIgnoreCase)
			|| packageId.StartsWith("microsoft.netframework.referenceassemblies.net", StringComparison.OrdinalIgnoreCase);

	private static bool IsNetFrameworkReferenceAssemblyPath(string path)
		=> path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
			&& !path.Contains('\\')
			&& !path.Contains("../", StringComparison.Ordinal)
			&& !Path.GetFileName(path).Contains("..", StringComparison.Ordinal);

	private static string? TryExtractNetFrameworkReferenceAssemblyFromFrameworkRootPath(string path, string version)
	{
		const string Marker = ".NETFramework/";
		int marker = path.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
		return marker < 0 ? null : CanonicalNetFxPath(path[(marker + Marker.Length)..], version);
	}

	private static bool IsSameNetFrameworkVersion(string left, string right)
	{
		if (!Version.TryParse(left.TrimStart('v', 'V'), out Version? leftVersion)
			|| !Version.TryParse(right.TrimStart('v', 'V'), out Version? rightVersion))
		{
			return false;
		}

		return (leftVersion.Major, Math.Max(0, leftVersion.Minor), Math.Max(0, leftVersion.Build))
			== (rightVersion.Major, Math.Max(0, rightVersion.Minor), Math.Max(0, rightVersion.Build));
	}

	private static string BuildPolicy(ITaskItem item, TargetFramework target, bool codeStyle, string? language = null)
	{
		string analysisLevel = item.GetMetadata("AnalysisLevel");
		string effectiveLevel = item.GetMetadata("EffectiveAnalysisLevel");
		string canonicalLevel = CanonicalizeAnalysisLevel(analysisLevel, effectiveLevel, target, out string parsedSuffix);
		string suffix = item.GetMetadata("AnalysisLevelSuffix");
		SplitAnalysisLevel(canonicalLevel, out _, out string canonicalSuffix);
		string effectiveSuffix = string.IsNullOrWhiteSpace(suffix) ? parsedSuffix : suffix;
		StringBuilder builder = new(codeStyle ? "Microsoft.NET.Sdk/codestyle/" + language : "Microsoft.NET.Sdk/analyzers");
		AppendPolicyValue(builder, "AnalysisLevel", canonicalLevel);
		AppendPolicyValue(builder, "AnalysisMode", item.GetMetadata("AnalysisMode"));
		if (!StringEquals(effectiveSuffix, canonicalSuffix))
			AppendPolicyValue(builder, "AnalysisLevelSuffix", effectiveSuffix);

		if (codeStyle)
		{
			string styleLevel = item.GetMetadata("AnalysisLevelStyle");
			string styleMode = item.GetMetadata("AnalysisModeStyle");
			if (!StringEquals(styleLevel, analysisLevel)) AppendPolicyValue(builder, "AnalysisLevelStyle", styleLevel);
			if (!StringEquals(styleMode, item.GetMetadata("AnalysisMode"))) AppendPolicyValue(builder, "AnalysisModeStyle", styleMode);
			SplitAnalysisLevel(string.IsNullOrWhiteSpace(styleLevel) ? analysisLevel : styleLevel, out _, out string parsedStyleSuffix);
			string styleSuffix = item.GetMetadata("AnalysisLevelSuffixStyle");
			string fallback = string.IsNullOrWhiteSpace(styleLevel) ? effectiveSuffix : parsedSuffix;
			if (!StringEquals(styleSuffix, parsedStyleSuffix) && !StringEquals(styleSuffix, fallback))
				AppendPolicyValue(builder, "AnalysisLevelSuffixStyle", styleSuffix);
		}
		else
		{
			string rulesVersion = item.GetMetadata("MicrosoftCodeAnalysisNetAnalyzersRulesVersion");
			if (!StringEquals(rulesVersion, TrimTrailingDotZero(effectiveLevel)))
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
		SplitAnalysisLevel(analysisLevel, out string prefix, out suffix);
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

	private static string? TryGetKnownNuGetFrameworkPackPackageId(string packageId)
		=> packageId.ToLowerInvariant() switch
		{
			"microsoft.netcore.app.ref" => "Microsoft.NETCore.App.Ref",
			"microsoft.aspnetcore.app.ref" => "Microsoft.AspNetCore.App.Ref",
			"microsoft.windowsdesktop.app.ref" => "Microsoft.WindowsDesktop.App.Ref",
			_ => null,
		};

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

	private static void SplitAnalysisLevel(string value, out string prefix, out string suffix)
	{
		int separator = value.IndexOf('-');
		if (separator <= 0 || separator == value.Length - 1)
			(prefix, suffix) = ("", "");
		else
			(prefix, suffix) = (value[..separator], value[(separator + 1)..]);
	}

	private static string TrimTrailingDotZero(string value)
	{
		while (value.EndsWith(".0", StringComparison.Ordinal))
			value = value[..^2];
		return value;
	}

	private static string? TryGetSdkCodeStyleLanguageSegment(string language)
		=> language.Equals("C#", StringComparison.OrdinalIgnoreCase)
			|| language.Equals("CSharp", StringComparison.OrdinalIgnoreCase)
			|| language.Equals("cs", StringComparison.OrdinalIgnoreCase) ? "cs" : null;

	private static bool VersionEquals(string value, Version version)
		=> Version.TryParse(value, out Version? parsed)
			? parsed.Major == version.Major && Math.Max(0, parsed.Minor) == version.Minor
			: int.TryParse(value, out int major) && major == version.Major && version.Minor == 0;

	private static bool VersionGreaterThanOrEquals(string value, Version version)
		=> Version.TryParse(value, out Version? parsed)
			? parsed.Major > version.Major || (parsed.Major == version.Major && Math.Max(0, parsed.Minor) >= version.Minor)
			: int.TryParse(value, out int major) && major >= version.Major && version.Minor == 0;

	private static bool IsTrue(string value) => value.Equals("true", StringComparison.OrdinalIgnoreCase);

	private static bool StringEquals(string? left, string? right)
		=> (left ?? "").Equals(right ?? "", StringComparison.OrdinalIgnoreCase);

	internal readonly struct TargetFramework
	{
		public string? Alias { get; }

		public string? Identifier { get; }

		public string? VersionString { get; }

		public Version? Version { get; }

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

	private static void WriteValues(TextWriter writer, string section, IEnumerable<string> values, bool required = false)
	{
		List<string> list = values.ToList();
		if (!required && list.Count == 0)
			return;
		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(section));
		foreach (string value in list)
			writer.WriteLine(value);
	}

	private static void WritePaths(TextWriter writer, string section, List<string> paths, bool required = false)
	{
		if (!required && paths.Count == 0)
			return;
		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(section));
		EmitCompressed(writer, paths, 0);
	}

	private static List<string> PreparePaths(
		string[]? items,
		CachePathResolver resolver,
		string section,
		string projectFilePath,
		Action<ProjectDataDuplicateItemDiagnostic>? reporter)
		=> DistinctPaths(
			(items ?? []).Where(static item => !string.IsNullOrEmpty(item)).Select(resolver.ToPortable),
			section, projectFilePath, reporter);

	private static List<string> DistinctPaths(
		IEnumerable<string> paths,
		string section,
		string projectFilePath,
		Action<ProjectDataDuplicateItemDiagnostic>? reporter)
	{
		List<string> result = [];
		HashSet<string> seen = new(PathComparer);
		foreach (string path in paths)
			AddDistinctPath(result, seen, path, section, projectFilePath, reporter);
		result.Sort(ComparePaths);
		return result;
	}

	private static void AddDistinctPath(
		List<string> result,
		HashSet<string> seen,
		string path,
		string section,
		string projectFilePath,
		Action<ProjectDataDuplicateItemDiagnostic>? reporter)
	{
		if (seen.Add(path))
			result.Add(path);
		else
			reporter?.Invoke(new(projectFilePath, section, path));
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
		List<string> paths = [];
		Dictionary<string, ITaskItem> lookup = new(PathComparer);
		foreach (ITaskItem? item in items ?? [])
		{
			if (string.IsNullOrEmpty(item?.ItemSpec))
				continue;
			string path = resolver.ToPortable(item.ItemSpec);
			if (lookup.TryAdd(path, item))
				paths.Add(path);
			else
				duplicateItemReporter?.Invoke(new(projectFilePath, section, path));
		}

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
		List<string> paths = [];
		foreach (var item in items)
		{
			if (lookup.TryAdd(item.Key, item.Value))
				paths.Add(item.Key);
		}

		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(CacheFormat.Sections.MetadataReferences));
		EmitCompressed(writer, paths, 0, lookup, EmitMetadataReferenceMetadata);
	}

	internal static void EmitCompressed(StringBuilder builder, List<string> paths, int indent)
	{
		using var writer = new StringWriter(builder);
		EmitCompressed(writer, paths, indent);
	}

	private static void EmitCompressed(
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
			List<Entry> directories = [];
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

			foreach (Entry entry in directories)
			{
				WriteIndent(writer, depth);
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

			foreach (Leaf file in node.Files)
			{
				WriteIndent(writer, depth);
				writer.WriteLine(file.Name);
				EmitMetadata(file, depth + 1);
			}
		}

		void EmitMetadata(Leaf leaf, int depth)
		{
			if (lookup?.TryGetValue(leaf.Path, out ITaskItem? item) == true)
				emitMetadata!(writer, depth, item);
		}
	}

	private static void EmitSourceMetadata(TextWriter writer, int indent, ITaskItem item)
		=> WriteMetadata(writer, indent, "@link=", item.GetMetadata(ProjectItems.Compile.Link).Replace('\\', '/'));

	private static void EmitProjectReferenceMetadata(TextWriter writer, int indent, ITaskItem item)
	{
		if (item.GetMetadata(ProjectItems.ProjectReference.ReferenceOutputAssembly).Equals("false", StringComparison.OrdinalIgnoreCase))
			WriteMetadata(writer, indent, "@ReferenceOutputAssembly=", "false");
	}

	private static void EmitEmbeddedMetadata(TextWriter writer, int indent, ITaskItem item)
	{
		WriteMetadata(writer, indent, "@Generator=", item.GetMetadata(ProjectItems.EmbeddedResource.Generator));
		WriteMetadata(writer, indent, "@LastGenOutput=", item.GetMetadata(ProjectItems.EmbeddedResource.LastGenOutput));
		WriteMetadata(writer, indent, "@CustomToolNamespace=", item.GetMetadata(ProjectItems.EmbeddedResource.CustomToolNamespace));
		WriteMetadata(writer, indent, "@StronglyTypedLanguage=", item.GetMetadata(ProjectItems.EmbeddedResource.StronglyTypedLanguage));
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
		WriteIndent(writer, indent);
		writer.WriteLine(name + value);
	}

	private static void WriteIndent(TextWriter writer, int count)
	{
		for (int i = 0; i < count; i++)
			writer.Write(' ');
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

	private sealed record Inputs(
		string ProjectFilePath,
		bool WriteHeader,
		bool IsPrimary,
		bool LastDtbSucceeded,
		ITaskItem[]? SliceDimensions,
		ITaskItem[]? Properties,
		string[]? CommandLineArguments,
		ITaskItem[]? SourceFiles,
		ITaskItem[]? MetadataReferences,
		ITaskItem[]? AnalyzerReferences,
		string[]? AnalyzerConfigFiles,
		string[]? AdditionalFiles,
		ITaskItem[]? EmbeddedResources,
		ITaskItem[]? ProjectReferences,
		string[]? Capabilities,
		ITaskItem[]? SdkKnownAnalyzerPacks,
		ITaskItem[]? SdkAnalyzerConfigPolicy,
		Action<ProjectDataDuplicateItemDiagnostic>? DuplicateItemReporter);

	private sealed class Trie
	{
		public SortedDictionary<string, Trie> Directories { get; } = new(PathComparer);

		public List<Leaf> Files { get; } = [];
	}

	private readonly record struct Leaf(string Name, string Path);

	private readonly record struct Entry(string Name, Trie? Directory, Leaf? File);
}

internal readonly record struct ProjectDataDuplicateItemDiagnostic(
	string ProjectFilePath,
	string Section,
	string ItemSpec);

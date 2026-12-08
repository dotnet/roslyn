// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;

namespace Microsoft.NET.ProjectData;

public sealed class CachePathResolver
{
	private static readonly string[] Sentinels =
	[
		PathSentinels.Nuget,
		PathSentinels.NugetPp,
		PathSentinels.Dotnet,
		PathSentinels.NetFxRef,
		PathSentinels.NetSdk,
		PathSentinels.Path,
	];
	private static readonly ConcurrentDictionary<string, SdkAnalysisLevelDefaults> SdkDefaults = new(StringComparers.Paths);
	private readonly string[] nugetFolders, dotnetRoots;
	private readonly string? netFxRefRoot;
	private readonly string? netSdkPath;

	public CachePathResolver()
		: this(null, null, ResolveDotNetRootsFromEnvironment(), ResolveNuGetFoldersFromEnvironment(), ResolveNetFxRefRootFromEnvironment())
	{
	}

	public CachePathResolver(string sdkVersion)
		: this(sdkVersion, null, ResolveDotNetRootsFromEnvironment(), ResolveNuGetFoldersFromEnvironment(), ResolveNetFxRefRootFromEnvironment())
		=> ArgumentException.ThrowIfNullOrEmpty(sdkVersion);

	public CachePathResolver(string sdkVersion, string sdkPath)
		: this(sdkVersion, sdkPath, ResolveDotNetRootsFromEnvironment(), ResolveNuGetFoldersFromEnvironment(), ResolveNetFxRefRootFromEnvironment())
	{
		ArgumentException.ThrowIfNullOrEmpty(sdkVersion);
		ArgumentException.ThrowIfNullOrEmpty(sdkPath);
	}

	internal CachePathResolver(
		string? sdkVersion,
		string? sdkPath,
		IReadOnlyList<string> dotnetRoots,
		IReadOnlyList<string> nugetFolders,
		string? netFxRefRoot)
	{
		ArgumentNullException.ThrowIfNull(dotnetRoots);
		ArgumentNullException.ThrowIfNull(nugetFolders);
		this.dotnetRoots = [.. dotnetRoots.Select(NormalizeFolderPath).Distinct(StringComparers.Paths)];
		this.nugetFolders = [.. nugetFolders.Select(NormalizeFolderPath).Distinct(StringComparers.Paths)];
		this.netFxRefRoot = string.IsNullOrEmpty(netFxRefRoot) ? null : NormalizeFolderPath(netFxRefRoot);

		if (!string.IsNullOrEmpty(sdkPath))
		{
			this.netSdkPath = NormalizeFolderPath(sdkPath);
			this.dotnetRoots = AddSdkDotNetRoot(this.dotnetRoots, this.netSdkPath);
		}
		else if (!string.IsNullOrEmpty(sdkVersion))
		{
			this.netSdkPath = this.LocateSdkPath(sdkVersion) ?? this.GuessSdkPath(sdkVersion);
		}
	}

	public bool IsNetSdkBound => this.netSdkPath is not null;

	public string ToAbsolute(string portablePath, string projectDirectory)
	{
		ArgumentNullException.ThrowIfNull(portablePath);
		ArgumentNullException.ThrowIfNull(projectDirectory);
		return this.TryResolveLeadingSentinel(portablePath, projectDirectory, out string? result)
			? result
			: ResolveProjectRelativePath(portablePath, projectDirectory);
	}

	public string MakeAbsolute(string text, string projectDirectory)
	{
		ArgumentNullException.ThrowIfNull(text);
		ArgumentNullException.ThrowIfNull(projectDirectory);
		if (!text.Contains('<'))
			return text;
		foreach (string sentinel in Sentinels)
		{
			int index = text.IndexOf(sentinel, StringComparison.Ordinal);
			bool requiresSlash = sentinel != PathSentinels.Path;
			if (index < 0 || (requiresSlash && (index + sentinel.Length >= text.Length || text[index + sentinel.Length] != '/')))
				continue;
			int bodyStart = index + sentinel.Length + (requiresSlash ? 1 : 0);
			return text[..index] + this.ResolveSentinel(sentinel, text[bodyStart..], projectDirectory);
		}

		return text;
	}

	public string? FindRefPackDirectory(string packName, string? targetFramework)
		=> FindHighestVersionDirectory(
			this.dotnetRoots.Select(root => Path.Join(root, "packs", packName)),
			ParseTfmMajor(targetFramework));

	public string? FindNuGetFrameworkPackDirectory(string packName, string? targetFramework)
		=> this.FindSdkKnownPackage(packName, targetFramework, analyzer: false);

	public string? FindSdkAnalyzerPackDirectory(string packageId, string? targetFramework)
		=> this.FindSdkKnownPackage(packageId, targetFramework, analyzer: true);

	public string? ResolveNetFrameworkReferenceAssembly(string entry)
	{
		if (!IsSafeNetFrameworkReferenceAssemblyEntry(entry))
			return null;
		if (this.netFxRefRoot is not null)
		{
			string installed = Join(this.netFxRefRoot, entry);
			if (File.Exists(installed))
				return installed;
		}

		int slash = entry.IndexOf('/');
		if (slash <= 0)
			return null;
		string version = entry[..slash];
		string? packageId = GetNetFrameworkReferenceAssembliesPackageId(version);
		string? package = packageId is null ? null : this.FindHighestNuGetPackageDirectory(packageId, null);
		package ??= this.FindHighestNuGetPackageDirectory("Microsoft.NETFramework.ReferenceAssemblies", null);
		if (package is null)
			return null;
		string candidate = Path.Join(package, "build", ".NETFramework", entry.Replace('/', Path.DirectorySeparatorChar));
		return File.Exists(candidate) ? candidate : null;
	}

	public bool TryResolveNetFrameworkReferenceAssemblyPath(string portablePath, out string? resolvedPath)
	{
		const string prefix = PathSentinels.NetFxRef + "/";
		if (!portablePath.StartsWith(prefix, StringComparison.Ordinal))
		{
			resolvedPath = null;
			return false;
		}

		resolvedPath = this.ResolveNetFrameworkReferenceAssembly(portablePath[prefix.Length..]);
		return true;
	}

	public IEnumerable<string> ResolveSdkAnalyzerConfigPolicy(string policy, string? targetFramework)
	{
		if (this.netSdkPath is null || !TryParsePolicy(policy, out string identity, out Dictionary<string, string> properties))
			yield break;
		string? file = null;
		if (string.Equals(identity, "Microsoft.NET.Sdk/analyzers", StringComparison.OrdinalIgnoreCase))
		{
			file = this.ResolveNetAnalyzersConfigFile(properties, targetFramework);
		}
		else
		{
			const string prefix = "Microsoft.NET.Sdk/codestyle/";
			if (identity.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
			{
				string language = identity[prefix.Length..];
				if (IsSafePathSegment(language))
					file = this.ResolveCodeStyleConfigFile(language, properties, targetFramework);
			}
		}

		if (file is not null)
			yield return file;
	}

	internal static string RepairLegacyCrossRootPath(string portablePath)
	{
		if (!OperatingSystem.IsWindows())
			return portablePath;
		int start = 0;
		while (portablePath.AsSpan(start).StartsWith("../"))
			start += 3;
		if (start == 0)
			return portablePath;
		ReadOnlySpan<char> rest = portablePath.AsSpan(start);
		return (rest.Length >= 3 && char.IsAsciiLetter(rest[0]) && rest[1] == ':' && rest[2] == '/')
			|| rest.StartsWith("//")
				? rest.ToString()
				: portablePath;
	}

	private bool TryResolveLeadingSentinel(string path, string projectDirectory, out string result)
	{
		foreach (string sentinel in Sentinels)
		{
			if (sentinel == PathSentinels.Path)
				continue;
			string prefix = sentinel + "/";
			if (path.StartsWith(prefix, StringComparison.Ordinal))
			{
				result = this.ResolveSentinel(sentinel, path[prefix.Length..], projectDirectory);
				return true;
			}
		}

		result = "";
		return false;
	}

	private string ResolveSentinel(string sentinel, string body, string projectDirectory)
		=> sentinel switch
		{
			PathSentinels.Nuget => ResolveFromRoots(this.nugetFolders, body),
			PathSentinels.NugetPp => this.ResolveNuGetPpPath(body, projectDirectory),
			PathSentinels.Dotnet => ResolveFromRoots(this.dotnetRoots, body),
			PathSentinels.NetFxRef => this.ResolveNetFrameworkReferenceAssembly(body) ?? body.Replace('/', Path.DirectorySeparatorChar),
			PathSentinels.NetSdk => Join(this.RequireNetSdkPath(), body),
			PathSentinels.Path => ResolveProjectRelativePath(body, projectDirectory),
			_ => throw new InvalidOperationException($"Unhandled sentinel '{sentinel}'."),
		};

	private static string ResolveFromRoots(string[] roots, string relativePath)
	{
		string? existing = roots.Select(root => Join(root, relativePath)).FirstOrDefault(File.Exists);
		return existing ?? (roots.Length == 0 ? relativePath.Replace('/', Path.DirectorySeparatorChar) : Join(roots[0], relativePath));
	}

	private static string ResolveProjectRelativePath(string portablePath, string projectDirectory)
	{
		string path = RepairLegacyCrossRootPath(portablePath).Replace('/', Path.DirectorySeparatorChar);
		return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Join(projectDirectory, path));
	}

	private string ResolveNuGetPpPath(string relativePath, string projectDirectory)
	{
		string objDirectory = Path.Join(projectDirectory, "obj");
		if (!IsSafeRelativePath(relativePath))
			return Path.Join(objDirectory, "NuGet");
		string suffix = relativePath.Replace('/', Path.DirectorySeparatorChar);
		try
		{
			if (Directory.Exists(objDirectory))
			{
				string? candidate = FindNuGetPpFile(objDirectory, suffix, debug: true)
					?? FindNuGetPpFile(objDirectory, suffix, debug: false);
				if (candidate is not null)
					return candidate;
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		return Path.Join(objDirectory, "NuGet", suffix);
	}

	private static string? FindNuGetPpFile(string objDirectory, string suffix, bool debug)
	{
		string debugSegment = $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}";
		return Directory.EnumerateDirectories(objDirectory, "NuGet", SearchOption.AllDirectories)
			.Where(path => path.Contains(debugSegment, StringComparison.OrdinalIgnoreCase) == debug)
			.SelectMany(path => Directory.EnumerateDirectories(path).OrderByDescending(Directory.GetLastWriteTimeUtc))
			.Select(path => Path.Join(path, suffix))
			.FirstOrDefault(File.Exists);
	}

	private static bool IsSafeRelativePath(string path)
		=> !string.IsNullOrEmpty(path)
			&& path[0] is not ('/' or '\\')
			&& !Path.IsPathRooted(path)
			&& !path.Split(['/', '\\']).Contains("..", StringComparer.Ordinal);

	private string? FindSdkKnownPackage(
		string packageId,
		string? targetFramework,
		bool analyzer)
	{
		if (string.IsNullOrWhiteSpace(packageId))
			return null;
		bool found = analyzer
			? SdkKnownPackResolver.TryGetSdkAnalyzerPackVersionForSdk(this.netSdkPath, packageId, targetFramework, out string? version)
			: SdkKnownPackResolver.TryGetTargetingPackVersionForSdk(this.netSdkPath, packageId, targetFramework, out version);
		if (found)
		{
			string? exact = this.FindNuGetPackageDirectory(packageId, version);
			if (exact is not null)
				return exact;
		}

		return this.FindHighestNuGetPackageDirectory(packageId, ParseTfmMajor(targetFramework));
	}

	private string? FindNuGetPackageDirectory(string packageId, string? version)
	{
		if (string.IsNullOrWhiteSpace(version))
			return null;
		return this.nugetFolders
			.Select(root => FindChildDirectory(root, packageId))
			.OfType<string>()
			.Select(package => FindChildDirectory(package, version))
			.FirstOrDefault(static directory => directory is not null);
	}

	private string? FindHighestNuGetPackageDirectory(string packageId, int? requiredMajor)
		=> FindHighestVersionDirectory(
			this.nugetFolders.Select(root => FindChildDirectory(root, packageId)).OfType<string>(),
			requiredMajor);

	private static string? FindHighestVersionDirectory(IEnumerable<string> roots, int? requiredMajor)
	{
		(string? Path, PackageVersion Version) best = roots
			.Where(Directory.Exists)
			.SelectMany(Directory.EnumerateDirectories)
			.Select(path => (Path: path, Parsed: PackageVersion.TryParse(Path.GetFileName(path), out PackageVersion version), Version: version))
			.Where(candidate => candidate.Parsed && (!requiredMajor.HasValue || candidate.Version.Version.Major == requiredMajor))
			.Select(candidate => ((string?)candidate.Path, candidate.Version))
			.DefaultIfEmpty()
			.MaxBy(static candidate => candidate.Version);
		return best.Path;
	}

	private string RequireNetSdkPath()
		=> this.netSdkPath ?? throw new InvalidOperationException(
			"This CachePathResolver was constructed without an SDK binding and cannot resolve <NETSDK> paths. " +
			"Check IsNetSdkBound before calling ToAbsolute on paths that may contain the <NETSDK> sentinel.");

	private string? LocateSdkPath(string version)
		=> this.dotnetRoots
			.Select(root => Path.Join(root, "sdk", version))
			.FirstOrDefault(Directory.Exists) is string path
				? NormalizeFolderPath(path)
				: null;

	private string GuessSdkPath(string version)
		=> NormalizeFolderPath(Path.Join(this.dotnetRoots.FirstOrDefault() ?? "", "sdk", version));

	private string? ResolveNetAnalyzersConfigFile(Dictionary<string, string> properties, string? targetFramework)
	{
		SdkAnalysisLevelDefaults defaults = this.GetSdkAnalysisLevelDefaults();
		string analysisLevel = Get(properties, "AnalysisLevel");
		(_, string levelSuffix) = SplitAnalysisLevel(analysisLevel);
		string effectiveLevel = ComputeEffectiveAnalysisLevel(analysisLevel, targetFramework, defaults);
		string rulesVersion = Get(properties, "MicrosoftCodeAnalysisNetAnalyzersRulesVersion");
		if (string.IsNullOrWhiteSpace(rulesVersion))
			rulesVersion = TrimTrailingDotZero(effectiveLevel);
		if (string.IsNullOrWhiteSpace(rulesVersion))
			return null;
		string mode = FirstValue(Get(properties, "AnalysisLevelSuffix"), levelSuffix, Get(properties, "AnalysisMode"));
		string warnAsError = FirstValue(
			Get(properties, "EffectiveCodeAnalysisTreatWarningsAsErrors"),
			Get(properties, "CodeAnalysisTreatWarningsAsErrors"));
		string fileName = $"analysislevel_{rulesVersion.Replace(".", "_")}_{NormalizeAnalysisMode(mode)}"
			+ (string.Equals(warnAsError, "true", StringComparison.OrdinalIgnoreCase) ? "_warnaserror" : "")
			+ ".globalconfig";
		return ExistingSdkFile("analyzers", "build", "config", fileName.ToLowerInvariant());
	}

	private string? ResolveCodeStyleConfigFile(string language, Dictionary<string, string> properties, string? targetFramework)
	{
		string analysisLevel = Get(properties, "AnalysisLevel");
		string analysisMode = Get(properties, "AnalysisMode");
		string styleLevel = FirstValue(Get(properties, "AnalysisLevelStyle"), analysisLevel);
		string styleMode = FirstValue(Get(properties, "AnalysisModeStyle"), analysisMode);
		(_, string levelSuffix) = SplitAnalysisLevel(analysisLevel);
		(_, string styleSuffix) = SplitAnalysisLevel(styleLevel);
		styleSuffix = FirstValue(Get(properties, "AnalysisLevelSuffixStyle"), styleSuffix, Get(properties, "AnalysisLevelSuffix"), levelSuffix);
		string effectiveStyleLevel = ComputeEffectiveAnalysisLevel(styleLevel, targetFramework, this.GetSdkAnalysisLevelDefaults());
		if (string.Equals(styleLevel, analysisLevel, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(styleMode, analysisMode, StringComparison.OrdinalIgnoreCase)
			&& !VersionGreaterThanOrEquals(effectiveStyleLevel, "11.0"))
		{
			return null;
		}

		string mode = NormalizeAnalysisMode(FirstValue(styleMode, styleSuffix)).ToLowerInvariant();
		return ExistingSdkFile("codestyle", language, "build", "config", $"analysislevelstyle_{mode}.globalconfig");
	}

	private string? ExistingSdkFile(params string[] parts)
	{
		string path = Path.Join([this.netSdkPath!, "Sdks", "Microsoft.NET.Sdk", .. parts]);
		return File.Exists(path) ? path : null;
	}

	private SdkAnalysisLevelDefaults GetSdkAnalysisLevelDefaults()
		=> this.netSdkPath is null
			? SdkAnalysisLevelDefaults.CreateFallback(null)
			: SdkDefaults.GetOrAdd(this.netSdkPath, ParseSdkAnalysisLevelDefaults);

	private static SdkAnalysisLevelDefaults ParseSdkAnalysisLevelDefaults(string sdkPath)
	{
		SdkAnalysisLevelDefaults fallback = SdkAnalysisLevelDefaults.CreateFallback(ParseSdkMajor(sdkPath));
		string path = Path.Join(sdkPath, "Sdks", "Microsoft.NET.Sdk", "targets", "Microsoft.NET.Sdk.Analyzers.targets");
		if (!File.Exists(path))
			return fallback;
		try
		{
			string content = File.ReadAllText(path);
			return new(
				FirstValue(ReadElement(content, "_NoneAnalysisLevel"), fallback.None),
				FirstValue(ReadElement(content, "_LatestAnalysisLevel"), fallback.Latest),
				FirstValue(ReadElement(content, "_PreviewAnalysisLevel"), fallback.Preview));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			System.Diagnostics.Trace.TraceWarning(
				$"[lscache] Failed to read SDK analysis-level defaults for {sdkPath}: {ex.Message}");
			return fallback;
		}
	}

	private static string? ReadElement(string content, string name)
	{
		string startTag = $"<{name}>";
		int start = content.IndexOf(startTag, StringComparison.Ordinal);
		int end = start < 0 ? -1 : content.IndexOf($"</{name}>", start += startTag.Length, StringComparison.Ordinal);
		if (start < startTag.Length || end < start)
			return null;
		string value = content[start..end].Trim();
		return value.Length == 0 || value.Contains('<') ? null : value;
	}

	private static bool TryParsePolicy(string policy, out string identity, out Dictionary<string, string> properties)
	{
		string[] segments = policy.Split('|');
		identity = segments.FirstOrDefault() ?? "";
		properties = new(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(identity))
			return false;
		foreach (string segment in segments.Skip(1))
		{
			int equals = segment.IndexOf('=');
			if (equals > 0)
			{
				properties[segment[..equals]] = segment[(equals + 1)..]
					.Replace("%3D", "=", StringComparison.OrdinalIgnoreCase)
					.Replace("%7C", "|", StringComparison.OrdinalIgnoreCase)
					.Replace("%25", "%", StringComparison.OrdinalIgnoreCase);
			}
		}

		return true;
	}

	private static string ComputeEffectiveAnalysisLevel(string analysisLevel, string? targetFramework, SdkAnalysisLevelDefaults defaults)
	{
		analysisLevel = FirstValue(analysisLevel, GetDefaultAnalysisLevel(targetFramework, defaults));
		(string prefix, _) = SplitAnalysisLevel(analysisLevel);
		string level = FirstValue(prefix, analysisLevel);
		if (string.Equals(level, "none", StringComparison.OrdinalIgnoreCase))
			return defaults.None;
		if (string.Equals(level, "latest", StringComparison.OrdinalIgnoreCase))
			return defaults.Latest;
		if (string.Equals(level, "preview", StringComparison.OrdinalIgnoreCase))
			return defaults.Preview;
		return level;
	}

	private static string GetDefaultAnalysisLevel(string? targetFramework, SdkAnalysisLevelDefaults defaults)
	{
		if (!TryParseNetTfm(targetFramework, out Version version) || version.Major < 5)
			return "";
		return VersionEquals(version, defaults.Latest) ? "latest" : $"{version.Major}.{version.Minor}";
	}

	private static (string Prefix, string Suffix) SplitAnalysisLevel(string value)
	{
		int separator = value.IndexOf('-');
		return separator <= 0 || separator == value.Length - 1
			? ("", "")
			: (value[..separator], value[(separator + 1)..]);
	}

	private static string NormalizeAnalysisMode(string mode)
	{
		if (string.Equals(mode, "AllEnabledByDefault", StringComparison.OrdinalIgnoreCase))
			return "All";
		if (string.Equals(mode, "AllDisabledByDefault", StringComparison.OrdinalIgnoreCase))
			return "None";
		return FirstValue(mode, "Default");
	}

	private static string TrimTrailingDotZero(string value)
	{
		while (value.EndsWith(".0", StringComparison.Ordinal))
			value = value[..^2];
		return value;
	}

	private static bool VersionGreaterThanOrEquals(string version, string minimum)
		=> PackageVersion.TryParse(version, out PackageVersion left)
			&& PackageVersion.TryParse(minimum, out PackageVersion right)
			&& left.CompareTo(right) >= 0;

	private static bool VersionEquals(Version left, string right)
		=> PackageVersion.TryParse(right, out PackageVersion version)
			&& left.Major == version.Version.Major
			&& left.Minor == version.Version.Minor;

	private static int? ParseTfmMajor(string? targetFramework)
		=> TryParseNetTfm(targetFramework, out Version version) ? version.Major : null;

	private static bool TryParseNetTfm(string? targetFramework, out Version version)
	{
		version = new(0, 0);
		int start = targetFramework?.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase) == true
			? "netcoreapp".Length
			: targetFramework?.StartsWith("net", StringComparison.OrdinalIgnoreCase) == true ? "net".Length : -1;
		if (start < 0)
			return false;
		int end = start;
		while (end < targetFramework!.Length && (char.IsDigit(targetFramework[end]) || targetFramework[end] == '.'))
			end++;
		string value = targetFramework[start..end];
		return value.Length > 0 && Version.TryParse(value.Contains('.') ? value : value + ".0", out version!);
	}

	private static int? ParseSdkMajor(string sdkPath)
		=> PackageVersion.TryParse(Path.GetFileName(sdkPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)), out PackageVersion version)
			? version.Version.Major
			: null;

	private static string Get(Dictionary<string, string> properties, string name)
		=> properties.GetValueOrDefault(name) ?? "";

	private static string FirstValue(params string?[] values)
		=> values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";

	private static string? FindChildDirectory(string parent, string name)
	{
		string direct = Path.Join(parent, name);
		if (Directory.Exists(direct))
			return direct;
		string lower = Path.Join(parent, name.ToLowerInvariant());
		return Directory.Exists(lower) ? lower : null;
	}

	private static bool IsSafePathSegment(string value)
		=> !string.IsNullOrWhiteSpace(value)
			&& value.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
			&& !value.Contains("..", StringComparison.Ordinal)
			&& !value.Contains('/')
			&& !value.Contains('\\');

	private static bool IsSafeNetFrameworkReferenceAssemblyEntry(string entry)
	{
		if (string.IsNullOrWhiteSpace(entry)
			|| !entry.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
			|| entry.Contains('\\')
			|| entry.Contains("../", StringComparison.Ordinal)
			|| entry.StartsWith('/'))
		{
			return false;
		}

		int slash = entry.IndexOf('/');
		return slash > 0 && IsSafeNetFrameworkVersion(entry[..slash]);
	}

	private static bool IsSafeNetFrameworkVersion(string version)
		=> version.StartsWith("v", StringComparison.OrdinalIgnoreCase)
			&& Version.TryParse(version[1..], out _)
			&& !version.Contains('/')
			&& !version.Contains('\\');

	private static string? GetNetFrameworkReferenceAssembliesPackageId(string version)
	{
		if (!IsSafeNetFrameworkVersion(version))
			return null;
		string[] parts = version[1..].Split('.');
		return parts.Length is 2 or 3
			? "Microsoft.NETFramework.ReferenceAssemblies.net" + string.Concat(parts)
			: null;
	}

	private static string[] AddSdkDotNetRoot(string[] roots, string sdkPath)
	{
		string? root = TryGetDotNetRootFromSdkPath(sdkPath);
		return root is null || roots.Contains(root, StringComparers.Paths) ? roots : [root, .. roots];
	}

	private static string? TryGetDotNetRootFromSdkPath(string sdkPath)
	{
		string sdkDirectory = NormalizeFolderPath(sdkPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string? sdkParent = Path.GetDirectoryName(sdkDirectory);
		return sdkParent is not null && string.Equals(Path.GetFileName(sdkParent), "sdk", StringComparison.OrdinalIgnoreCase)
			? Path.GetDirectoryName(sdkParent) is string root ? NormalizeFolderPath(root) : null
			: null;
	}

	private static string[] ResolveNuGetFoldersFromEnvironment()
	{
		string? configured = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
		if (!string.IsNullOrWhiteSpace(configured))
			return [NormalizeFolderPath(configured)];
		string? profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return string.IsNullOrEmpty(profile) ? [] : [NormalizeFolderPath(Path.Join(profile, ".nuget", "packages"))];
	}

	private static string[] ResolveDotNetRootsFromEnvironment()
		=> [.. EnumerateDotNetRoots().Where(Directory.Exists).Select(NormalizeFolderPath).Distinct(StringComparers.Paths)];

	private static IEnumerable<string> EnumerateDotNetRoots()
	{
		string? configured = Environment.GetEnvironmentVariable("DOTNET_ROOT");
		if (!string.IsNullOrWhiteSpace(configured))
			yield return configured;
		if (OperatingSystem.IsWindows())
		{
			string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
			if (!string.IsNullOrEmpty(programFiles))
				yield return Path.Join(programFiles, "dotnet");
		}
		else
		{
			yield return "/usr/share/dotnet";
			yield return "/usr/local/share/dotnet";
		}

		string? profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (string.IsNullOrEmpty(profile))
			profile = Environment.GetEnvironmentVariable("HOME");
		if (!string.IsNullOrEmpty(profile))
			yield return Path.Join(profile, ".dotnet");
	}

	private static string? ResolveNetFxRefRootFromEnvironment()
	{
		if (!OperatingSystem.IsWindows())
			return null;
		string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
		string path = Path.Join(programFiles, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework");
		return !string.IsNullOrEmpty(programFiles) && Directory.Exists(path) ? NormalizeFolderPath(path) : null;
	}

	private static string NormalizeFolderPath(string path)
		=> Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

	private static string Join(string root, string portablePath)
		=> Path.Join(root, portablePath.Replace('/', Path.DirectorySeparatorChar));

	private readonly record struct SdkAnalysisLevelDefaults(string None, string Latest, string Preview)
	{
		public static SdkAnalysisLevelDefaults CreateFallback(int? sdkMajor)
			=> new("4.0", sdkMajor is > 0 ? $"{sdkMajor}.0" : "", sdkMajor is > 0 ? $"{sdkMajor + 1}.0" : "");
	}

	private readonly record struct PackageVersion(Version Version, bool IsPrerelease, string Original) : IComparable<PackageVersion>
	{
		public int CompareTo(PackageVersion other)
		{
			int result = this.Version.CompareTo(other.Version);
			if (result != 0)
				return result;
			if (this.IsPrerelease != other.IsPrerelease)
				return this.IsPrerelease ? -1 : 1;
			return string.Compare(this.Original, other.Original, StringComparison.OrdinalIgnoreCase);
		}

		public static bool TryParse(string? value, out PackageVersion version)
		{
			version = default;
			if (string.IsNullOrWhiteSpace(value))
				return false;
			int dash = value.IndexOf('-');
			string numeric = dash < 0 ? value : value[..dash];
			if (!Version.TryParse(numeric, out Version? parsed))
				return false;
			version = new(parsed, dash >= 0, value);
			return true;
		}
	}
}

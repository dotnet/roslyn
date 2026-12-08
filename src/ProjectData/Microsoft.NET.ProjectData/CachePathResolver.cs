// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Xml.Linq;

namespace Microsoft.NET.ProjectData;

public sealed partial class CachePathResolver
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
			string sdkDirectory = this.netSdkPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			string? sdkParent = Path.GetDirectoryName(sdkDirectory);
			string? dotnetRoot = sdkParent is not null
				&& string.Equals(Path.GetFileName(sdkParent), "sdk", StringComparison.OrdinalIgnoreCase)
				&& Path.GetDirectoryName(sdkParent) is string root
				? NormalizeFolderPath(root)
				: null;
			if (dotnetRoot is not null && !this.dotnetRoots.Contains(dotnetRoot, StringComparers.Paths))
				this.dotnetRoots = [dotnetRoot, .. this.dotnetRoots];
		}
		else if (!string.IsNullOrEmpty(sdkVersion))
		{
			string? installed = this.dotnetRoots
				.Select(root => Path.Join(root, "sdk", sdkVersion))
				.FirstOrDefault(Directory.Exists);
			this.netSdkPath = NormalizeFolderPath(installed ?? Path.Join(this.dotnetRoots.FirstOrDefault() ?? "", "sdk", sdkVersion));
		}
	}
}

internal static class SdkKnownPackResolver
{
	public static bool TryGetTargetingPackVersionForSdk(
		string? sdkPath,
		string packName,
		string? targetFramework,
		out string? targetingPackVersion)
		=> TryGet(sdkPath, packName, targetFramework, analyzer: false, out targetingPackVersion);

	public static bool TryGetSdkAnalyzerPackVersionForSdk(
		string? sdkPath,
		string packageId,
		string? targetFramework,
		out string? packageVersion)
		=> TryGet(sdkPath, packageId, targetFramework, analyzer: true, out packageVersion);

	private static bool TryGet(string? sdkPath, string name, string? targetFramework, bool analyzer, out string? version)
	{
		version = null;
		if (string.IsNullOrWhiteSpace(sdkPath) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(targetFramework))
			return false;
		string fullPath = Path.GetFullPath(sdkPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (string.Equals(Path.GetFileName(fullPath), "Sdks", StringComparison.OrdinalIgnoreCase))
			fullPath = Path.GetDirectoryName(fullPath) ?? fullPath;
		KnownPacks knownPacks = Parse(fullPath);
		KnownPack[] packs = analyzer ? knownPacks.Analyzers : knownPacks.Frameworks;
		KnownPack match = Array.Find(
			packs,
			pack => string.Equals(pack.Name, name, StringComparison.OrdinalIgnoreCase)
				&& TargetFrameworkMatches(pack.TargetFramework, targetFramework));
		version = match.Version;
		return version is not null;
	}

	private static KnownPacks Parse(string sdkPath)
	{
		string path = Path.Join(sdkPath, "Microsoft.NETCoreSdk.BundledVersions.props");
		if (!File.Exists(path))
			return KnownPacks.Empty;
		try
		{
			XDocument document = XDocument.Load(path);
			List<KnownPack> frameworks = [];
			List<KnownPack> analyzers = [];
			foreach (XElement element in document.Descendants())
			{
				bool framework = element.Name.LocalName == "KnownFrameworkReference";
				bool analyzer = string.Equals(element.Name.LocalName, "KnownILLinkPack", StringComparison.OrdinalIgnoreCase);
				if (!framework && !analyzer)
					continue;
				string? targetFramework = (string?)element.Attribute("TargetFramework");
				string? name = (string?)element.Attribute(framework ? "TargetingPackName" : "Include");
				string? version = (string?)element.Attribute(framework ? "TargetingPackVersion" : "ILLinkPackVersion");
				if (!string.IsNullOrWhiteSpace(targetFramework) && !string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(version))
					(framework ? frameworks : analyzers).Add(new(targetFramework, name, version));
			}

			return new([.. frameworks], [.. analyzers]);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
		{
			System.Diagnostics.Trace.TraceWarning($"[lscache] Failed to parse known-pack metadata from {path}: {ex.Message}");
			return KnownPacks.Empty;
		}
	}

	private static bool TargetFrameworkMatches(string known, string requested)
		=> string.Equals(known, requested, StringComparison.OrdinalIgnoreCase)
			|| (TryParseTfm(known, allowPlatformSuffix: false, out string knownId, out Version knownVersion)
				&& TryParseTfm(requested, allowPlatformSuffix: false, out string requestedId, out Version requestedVersion)
				&& string.Equals(knownId, requestedId, StringComparison.OrdinalIgnoreCase)
				&& knownVersion.Major == requestedVersion.Major
				&& knownVersion.Minor == requestedVersion.Minor);

	internal static bool TryParseTfm(string? tfm, bool allowPlatformSuffix, out string identifier, out Version version)
	{
		identifier = "";
		version = new(0, 0);
		if (string.IsNullOrEmpty(tfm))
			return false;
		int start = tfm.AsSpan().IndexOfAny("0123456789");
		if (start <= 0)
			return false;
		identifier = tfm[..start];
		int end = tfm.Length;
		if (allowPlatformSuffix)
		{
			end = start;
			while (end < tfm.Length && (char.IsDigit(tfm[end]) || tfm[end] == '.'))
				end++;
		}

		string value = tfm[start..end];
		return Version.TryParse(value.Contains('.') ? value : value + ".0", out version!);
	}

	private sealed record KnownPacks(KnownPack[] Frameworks, KnownPack[] Analyzers)
	{
		public static readonly KnownPacks Empty = new([], []);
	}

	private readonly record struct KnownPack(string TargetFramework, string Name, string Version);
}

public sealed partial class CachePathResolver
{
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
		string? package = packageId is null ? null : this.FindNuGetPackageDirectory(packageId, null, null);
		package ??= this.FindNuGetPackageDirectory("Microsoft.NETFramework.ReferenceAssemblies", null, null);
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
			return [];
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
				if (!string.IsNullOrWhiteSpace(language)
					&& language.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
					&& !language.Contains("..", StringComparison.Ordinal)
					&& !language.Contains('/')
					&& !language.Contains('\\'))
				{
					file = this.ResolveCodeStyleConfigFile(language, properties, targetFramework);
				}
			}
		}

		return file is null ? [] : [file];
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
		=> roots.Select(root => Join(root, relativePath)).FirstOrDefault(File.Exists)
			?? (roots.Length == 0 ? relativePath.Replace('/', Path.DirectorySeparatorChar) : Join(roots[0], relativePath));

	private static string ResolveProjectRelativePath(string portablePath, string projectDirectory)
	{
		string path = RepairLegacyCrossRootPath(portablePath).Replace('/', Path.DirectorySeparatorChar);
		return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Join(projectDirectory, path));
	}

	private string ResolveNuGetPpPath(string relativePath, string projectDirectory)
	{
		string objDirectory = Path.Join(projectDirectory, "obj");
		if (string.IsNullOrEmpty(relativePath)
			|| relativePath[0] is '/' or '\\'
			|| Path.IsPathRooted(relativePath)
			|| relativePath.Split(['/', '\\']).Contains("..", StringComparer.Ordinal))
		{
			return Path.Join(objDirectory, "NuGet");
		}

		string suffix = relativePath.Replace('/', Path.DirectorySeparatorChar);
		try
		{
			if (Directory.Exists(objDirectory))
			{
				// Committed caches are produced from Debug builds, so prefer their latest restore output.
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
		return this.FindNuGetPackageDirectory(packageId, found ? version : null, ParseTfmMajor(targetFramework));
	}

	private string? FindNuGetPackageDirectory(string packageId, string? version, int? requiredMajor)
	{
		string[] packageRoots =
		[
			.. this.nugetFolders
			.Select(root => FindChildDirectory(root, packageId))
			.OfType<string>()
		];
		if (!string.IsNullOrWhiteSpace(version))
		{
			string? exact = packageRoots
				.Select(package => FindChildDirectory(package, version))
				.FirstOrDefault(static directory => directory is not null);
			if (exact is not null)
				return exact;
		}

		return FindHighestVersionDirectory(packageRoots, requiredMajor);
	}

	private static string? FindHighestVersionDirectory(IEnumerable<string> roots, int? requiredMajor)
	{
		(string? Path, PackageVersion Version) best = roots
			.Where(Directory.Exists)
			.SelectMany(Directory.EnumerateDirectories)
			.Select(path => (Path: path, Parsed: PackageVersion.TryParse(Path.GetFileName(path), out PackageVersion version), Version: version))
			.Where(candidate => candidate.Parsed && (!requiredMajor.HasValue || candidate.Version.Version.Major == requiredMajor))
			.Select(candidate => ((string?)candidate.Path, candidate.Version))
			.OrderByDescending(static candidate => candidate.Version.Version)
			.ThenBy(static candidate => candidate.Version.IsPrerelease)
			.ThenByDescending(static candidate => candidate.Version.Original, StringComparer.OrdinalIgnoreCase)
			.FirstOrDefault();
		return best.Path;
	}

	private string RequireNetSdkPath()
		=> this.netSdkPath ?? throw new InvalidOperationException(
			"This CachePathResolver was constructed without an SDK binding and cannot resolve <NETSDK> paths. " +
			"Check IsNetSdkBound before calling ToAbsolute on paths that may contain the <NETSDK> sentinel.");

	private string? ResolveNetAnalyzersConfigFile(Dictionary<string, string> properties, string? targetFramework)
	{
		SdkAnalysisLevelDefaults defaults = this.GetSdkAnalysisLevelDefaults();
		(string effectiveLevel, string levelSuffix) = ResolveAnalysisLevel(properties.GetValueOrDefault("AnalysisLevel") ?? "", targetFramework, defaults);
		string rulesVersion = properties.GetValueOrDefault("MicrosoftCodeAnalysisNetAnalyzersRulesVersion") ?? "";
		if (string.IsNullOrWhiteSpace(rulesVersion))
		{
			rulesVersion = effectiveLevel;
			while (rulesVersion.EndsWith(".0", StringComparison.Ordinal))
				rulesVersion = rulesVersion[..^2];
		}

		if (string.IsNullOrWhiteSpace(rulesVersion))
			return null;
		string mode = FirstValue(properties.GetValueOrDefault("AnalysisLevelSuffix"), levelSuffix, properties.GetValueOrDefault("AnalysisMode"));
		string warnAsError = FirstValue(
			properties.GetValueOrDefault("EffectiveCodeAnalysisTreatWarningsAsErrors"),
			properties.GetValueOrDefault("CodeAnalysisTreatWarningsAsErrors"));
		string fileName = $"analysislevel_{rulesVersion.Replace(".", "_")}_{NormalizeAnalysisMode(mode)}"
			+ (string.Equals(warnAsError, "true", StringComparison.OrdinalIgnoreCase) ? "_warnaserror" : "")
			+ ".globalconfig";
		string file = Path.Join(this.netSdkPath, "Sdks", "Microsoft.NET.Sdk", "analyzers", "build", "config", fileName.ToLowerInvariant());
		return File.Exists(file) ? file : null;
	}

	private string? ResolveCodeStyleConfigFile(string language, Dictionary<string, string> properties, string? targetFramework)
	{
		string analysisLevel = properties.GetValueOrDefault("AnalysisLevel") ?? "";
		string analysisMode = properties.GetValueOrDefault("AnalysisMode") ?? "";
		string styleLevel = FirstValue(properties.GetValueOrDefault("AnalysisLevelStyle"), analysisLevel);
		string styleMode = FirstValue(properties.GetValueOrDefault("AnalysisModeStyle"), analysisMode);
		(_, string levelSuffix) = ResolveAnalysisLevel(analysisLevel, targetFramework, this.GetSdkAnalysisLevelDefaults());
		(string effectiveStyleLevel, string styleSuffix) = ResolveAnalysisLevel(styleLevel, targetFramework, this.GetSdkAnalysisLevelDefaults());
		styleSuffix = FirstValue(properties.GetValueOrDefault("AnalysisLevelSuffixStyle"), styleSuffix, properties.GetValueOrDefault("AnalysisLevelSuffix"), levelSuffix);
		if (string.Equals(styleLevel, analysisLevel, StringComparison.OrdinalIgnoreCase)
			&& string.Equals(styleMode, analysisMode, StringComparison.OrdinalIgnoreCase)
			&& (!Version.TryParse(effectiveStyleLevel, out Version? effectiveStyleVersion) || effectiveStyleVersion.Major < 11))
		{
			return null;
		}

		string mode = NormalizeAnalysisMode(FirstValue(styleMode, styleSuffix)).ToLowerInvariant();
		string file = Path.Join(this.netSdkPath, "Sdks", "Microsoft.NET.Sdk", "codestyle", language, "build", "config", $"analysislevelstyle_{mode}.globalconfig");
		return File.Exists(file) ? file : null;
	}

	private SdkAnalysisLevelDefaults GetSdkAnalysisLevelDefaults()
		=> this.netSdkPath is null
			? SdkAnalysisLevelDefaults.CreateFallback(null)
			: ParseSdkAnalysisLevelDefaults(this.netSdkPath);

	private static SdkAnalysisLevelDefaults ParseSdkAnalysisLevelDefaults(string sdkPath)
	{
		string sdkVersion = Path.GetFileName(sdkPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
		int? sdkMajor = PackageVersion.TryParse(sdkVersion, out PackageVersion version) ? version.Version.Major : null;
		SdkAnalysisLevelDefaults fallback = SdkAnalysisLevelDefaults.CreateFallback(sdkMajor);
		string path = Path.Join(sdkPath, "Sdks", "Microsoft.NET.Sdk", "targets", "Microsoft.NET.Sdk.Analyzers.targets");
		if (!File.Exists(path))
			return fallback;
		try
		{
			XDocument document = XDocument.Load(path);
			string Value(string name, string defaultValue)
				=> document.Descendants(name).Select(static element => element.Value).FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))
					?? defaultValue;
			return new(
				Value("_NoneAnalysisLevel", fallback.None),
				Value("_LatestAnalysisLevel", fallback.Latest),
				Value("_PreviewAnalysisLevel", fallback.Preview));
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
		{
			System.Diagnostics.Trace.TraceWarning(
				$"[lscache] Failed to read SDK analysis-level defaults for {sdkPath}: {ex.Message}");
			return fallback;
		}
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

	private static (string Effective, string Suffix) ResolveAnalysisLevel(
		string analysisLevel,
		string? targetFramework,
		SdkAnalysisLevelDefaults defaults)
	{
		if (string.IsNullOrWhiteSpace(analysisLevel)
			&& targetFramework is not null
			&& (targetFramework.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase)
				|| (targetFramework.StartsWith("net", StringComparison.OrdinalIgnoreCase)
					&& targetFramework.Length > 3
					&& char.IsDigit(targetFramework[3])))
			&& SdkKnownPackResolver.TryParseTfm(targetFramework, allowPlatformSuffix: true, out _, out Version version)
			&& version.Major >= 5)
		{
			analysisLevel = Version.TryParse(defaults.Latest, out Version? latest)
				&& version.Major == latest.Major
				&& version.Minor == latest.Minor
					? "latest"
					: $"{version.Major}.{version.Minor}";
		}

		int separator = analysisLevel.IndexOf('-');
		bool hasSuffix = separator > 0 && separator < analysisLevel.Length - 1;
		string level = hasSuffix ? analysisLevel[..separator] : analysisLevel;
		string suffix = hasSuffix ? analysisLevel[(separator + 1)..] : "";
		string effective = level.ToLowerInvariant() switch
		{
			"none" => defaults.None,
			"latest" => defaults.Latest,
			"preview" => defaults.Preview,
			_ => level,
		};
		return (effective, suffix);
	}

	private static string NormalizeAnalysisMode(string mode)
		=> mode.ToLowerInvariant() switch
		{
			"allenabledbydefault" => "All",
			"alldisabledbydefault" => "None",
			_ => FirstValue(mode, "Default"),
		};

	private static int? ParseTfmMajor(string? targetFramework)
		=> SdkKnownPackResolver.TryParseTfm(targetFramework, allowPlatformSuffix: true, out _, out Version version)
			&& (targetFramework!.StartsWith("netcoreapp", StringComparison.OrdinalIgnoreCase)
				|| (targetFramework.StartsWith("net", StringComparison.OrdinalIgnoreCase)
					&& targetFramework.Length > 3
					&& char.IsDigit(targetFramework[3])))
				? version.Major
				: null;

	private static string FirstValue(params string?[] values)
		=> values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";

	private static string? FindChildDirectory(string parent, string name)
		=> new[] { Path.Join(parent, name), Path.Join(parent, name.ToLowerInvariant()) }.FirstOrDefault(Directory.Exists);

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
		if (slash <= 0)
			return false;
		ReadOnlySpan<char> version = entry.AsSpan(0, slash);
		return version.StartsWith("v", StringComparison.OrdinalIgnoreCase) && Version.TryParse(version[1..], out _);
	}

	private static string? GetNetFrameworkReferenceAssembliesPackageId(string version)
	{
		string[] parts = version[1..].Split('.');
		return parts.Length is 2 or 3
			? "Microsoft.NETFramework.ReferenceAssemblies.net" + string.Concat(parts)
			: null;
	}

	private static string[] ResolveNuGetFoldersFromEnvironment()
		=> Environment.GetEnvironmentVariable("NUGET_PACKAGES") is string folder && !string.IsNullOrWhiteSpace(folder)
			? [NormalizeFolderPath(folder)]
			: Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile
				? [NormalizeFolderPath(Path.Join(profile, ".nuget", "packages"))]
				: [];

	private static string[] ResolveDotNetRootsFromEnvironment()
	{
		bool windows = OperatingSystem.IsWindows();
		string? profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		if (string.IsNullOrEmpty(profile))
			profile = Environment.GetEnvironmentVariable("HOME");
		string? programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
		string?[] candidates =
		[
			Environment.GetEnvironmentVariable("DOTNET_ROOT"),
			windows && !string.IsNullOrEmpty(programFiles) ? Path.Join(programFiles, "dotnet") : null,
			windows ? null : "/usr/share/dotnet",
			windows ? null : "/usr/local/share/dotnet",
			string.IsNullOrEmpty(profile) ? null : Path.Join(profile, ".dotnet"),
		];

		return [.. candidates.OfType<string>().Where(Directory.Exists).Select(NormalizeFolderPath).Distinct(StringComparers.Paths)];
	}

	private static string? ResolveNetFxRefRootFromEnvironment()
	{
		string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
		string path = Path.Join(programFiles, "Reference Assemblies", "Microsoft", "Framework", ".NETFramework");
		return OperatingSystem.IsWindows() && !string.IsNullOrEmpty(programFiles) && Directory.Exists(path)
			? NormalizeFolderPath(path)
			: null;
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

	private readonly record struct PackageVersion(Version Version, bool IsPrerelease, string Original)
	{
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

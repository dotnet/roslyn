// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

public enum ProjectDataCacheSource
{
	None,
	ProjectFolder,
	UserFolder,
	UnsupportedMarker,
	Donor,
}

public readonly struct ProjectDataCacheReadResult
{
	public ProjectDataCacheReadResult(ImmutableArray<CachedSliceData> slices, ProjectDataCacheSource source)
		=> (this.Slices, this.Source) = (slices, source);

	public ImmutableArray<CachedSliceData> Slices { get; }

	public ProjectDataCacheSource Source { get; }
}

public static class CacheFileReader
{
	private const string CacheFileExtension = ".lscache";
	private const string VersionLinePrefix = "version=";
	private const int ProjectReferenceMetadataMinorVersion = 1;
	internal static readonly int CurrentMajorVersion = ParseMajorVersionOrThrow(CacheFormat.VersionHeader);

	public static string GetProjectFolderCacheFilePath(string projectFilePath) => projectFilePath + CacheFileExtension;

	public static string GetUserFolderCacheFilePath(string projectFilePath) => UserFolderCachePath.Compute(projectFilePath);

	public static string GetCacheBaseDirectory() => UserFolderCachePath.GetCacheBaseDirectory();

	public static Task<ImmutableArray<CachedSliceData>> ReadProjectCacheAsync(string projectFilePath, bool cacheInProject, CancellationToken cancellationToken)
		=> ReadProjectCacheAsync(projectFilePath, cacheInProject, stringPool: null, cancellationToken);

	public static Task<ImmutableArray<CachedSliceData>> ReadProjectCacheAsync(
		string projectFilePath, bool cacheInProject, StringPool? stringPool, CancellationToken cancellationToken)
		=> ReadProjectCacheAsync(projectFilePath, cacheInProject, new CachePathResolver(), stringPool, cancellationToken);

	public static Task<ImmutableArray<CachedSliceData>> ReadProjectCacheAsync(
		string projectFilePath, bool cacheInProject, CachePathResolver resolver, CancellationToken cancellationToken)
		=> ReadProjectCacheAsync(projectFilePath, cacheInProject, resolver, stringPool: null, cancellationToken);

	public static Task<ImmutableArray<ProjectDataSnapshot>> ReadProjectDataSnapshotsAsync(
		string projectFilePath, bool cacheInProject, string? solutionPath, StringPool? stringPool, CancellationToken cancellationToken)
		=> ReadProjectDataSnapshotsAsync(projectFilePath, cacheInProject, new CachePathResolver(), solutionPath, stringPool, cancellationToken);

	public static async Task<ImmutableArray<ProjectDataSnapshot>> ReadProjectDataSnapshotsAsync(
		string projectFilePath,
		bool cacheInProject,
		CachePathResolver resolver,
		string? solutionPath,
		StringPool? stringPool,
		CancellationToken cancellationToken)
	{
		ImmutableArray<CachedSliceData> slices = await ReadProjectCacheAsync(
			projectFilePath, cacheInProject, resolver, stringPool, cancellationToken).ConfigureAwait(false);
		ImmutableArray<ProjectDataSnapshot> snapshots = ProjectDataSnapshotFactory.CreateSnapshots(slices, solutionPath);
		cancellationToken.ThrowIfCancellationRequested();
		return snapshots;
	}

	public static Task<ImmutableArray<CachedSliceData>> ReadProjectCacheAsync(
		string projectFilePath, bool cacheInProject, CachePathResolver resolver, StringPool? stringPool, CancellationToken cancellationToken)
		=> ReadProjectCacheAsync(projectFilePath, cacheInProject, resolver, cancellationToken, stringPool);

	public static async Task<ImmutableArray<CachedSliceData>> ReadProjectCacheAsync(
		string projectFilePath,
		bool cacheInProject,
		CachePathResolver resolver,
		CancellationToken cancellationToken,
		StringPool? stringPool = null,
		ProjectDataDonorOptions? donorOptions = null)
		=> (await ReadProjectCacheWithSourceAsync(
			projectFilePath, cacheInProject, resolver, stringPool, cancellationToken, donorOptions).ConfigureAwait(false)).Slices;

	public static async Task<ProjectDataCacheReadResult> ReadProjectCacheWithSourceAsync(
		string projectFilePath,
		bool cacheInProject,
		CachePathResolver resolver,
		StringPool? stringPool,
		CancellationToken cancellationToken,
		ProjectDataDonorOptions? donorOptions)
	{
		cancellationToken.ThrowIfCancellationRequested();
		try
		{
			string projectCache = GetProjectFolderCacheFilePath(projectFilePath);
			if (File.Exists(projectCache))
				return new(await ReadCacheFileAsync(projectCache, projectFilePath, null, resolver, stringPool, cancellationToken).ConfigureAwait(false), ProjectDataCacheSource.ProjectFolder);
			bool hasUserFolder = UserFolderCachePath.TryCompute(projectFilePath, out string userCache);
			if (!hasUserFolder)
			{
				System.Diagnostics.Trace.TraceWarning(
					$"[lscache] User-folder cache root is unavailable for project {projectFilePath}; continuing with marker and donor fallback.");
			}
			else if (File.Exists(userCache))
			{
				return new(
					await ReadCacheFileAsync(userCache, projectFilePath, projectFilePath, resolver, stringPool, cancellationToken).ConfigureAwait(false),
					ProjectDataCacheSource.UserFolder);
			}

			if (hasUserFolder && UnsupportedProjectDataMarker.TryReadValid(projectFilePath, cancellationToken, out _))
				return new([], ProjectDataCacheSource.UnsupportedMarker);
			donorOptions ??= ProjectDataDonorOptions.Default;
			foreach (ProjectDataDonorCandidate donor in ProjectDataDonorIndex.EnumerateDonorCandidates(projectFilePath, donorOptions, cancellationToken))
			{
				cancellationToken.ThrowIfCancellationRequested();
				try
				{
					ImmutableArray<CachedSliceData> slices = await ReadCacheFileAsync(
						donor.FilePath, projectFilePath, projectFilePath, resolver, stringPool, cancellationToken).ConfigureAwait(false);
					if (!slices.IsEmpty)
					{
						donorOptions.TraceDonorUsed(donor.WorkspaceRoot);
						return new(slices, ProjectDataCacheSource.Donor);
					}
				}
				catch (Exception ex) when (IsRecoverableCacheReadException(ex))
				{
					donorOptions.TraceWarning(
						"[donor] Failed to read donor ProjectData file {0} for recipient project {1}: {2}",
						donor.FilePath,
						projectFilePath,
						ex.Message);
				}
			}

			return new([], ProjectDataCacheSource.None);
		}
		catch (Exception ex) when (IsRecoverableCacheReadException(ex))
		{
			System.Diagnostics.Trace.TraceWarning($"[lscache] Failed to read project cache for {projectFilePath}: {ex.Message}");
			return new([], ProjectDataCacheSource.None);
		}
	}

	public static string GetCacheFilePathForWatching(string projectFilePath, bool cacheInProject)
	{
		string projectCache = GetProjectFolderCacheFilePath(projectFilePath);
		return File.Exists(projectCache) ? projectCache : GetUserFolderCacheFilePath(projectFilePath);
	}

	private static async Task<ImmutableArray<CachedSliceData>> ReadCacheFileAsync(
		string cacheFilePath,
		string projectFilePath,
		string? expectedProjectFilePath,
		CachePathResolver resolver,
		StringPool? stringPool,
		CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		FileStream stream = OpenCacheFileForRead(cacheFilePath);
		await using (stream.ConfigureAwait(false))
		{
			using StreamReader reader = new(stream);
			return await ReadFromAsync(
				reader, resolver, Path.GetDirectoryName(projectFilePath)!, projectFilePath,
				expectedProjectFilePath, stringPool, cancellationToken).ConfigureAwait(false);
		}
	}

	internal static FileStream OpenCacheFileForRead(string cacheFilePath)
		=> new(cacheFilePath, new FileStreamOptions
		{
			Mode = FileMode.Open,
			Access = FileAccess.Read,
			Share = FileShare.Read | FileShare.Delete,
			Options = FileOptions.Asynchronous,
		});

	internal static bool TryParseMajorVersion(string? line, out int major)
	{
		major = -1;
		if (line is null || !line.StartsWith(VersionLinePrefix, StringComparison.Ordinal))
			return false;
		ReadOnlySpan<char> value = line.AsSpan(VersionLinePrefix.Length);
		int dot = value.IndexOf('.');
		if (!int.TryParse(dot < 0 ? value : value[..dot], out int parsed) || parsed <= 0)
			return false;
		major = parsed;
		return true;
	}

	public static async Task<ImmutableArray<CachedSliceData>> ReadFromAsync(
		TextReader reader,
		CachePathResolver resolver,
		string projectDirectory,
		string projectFilePath,
		string? expectedProjectFilePath,
		StringPool? stringPool,
		CancellationToken cancellationToken)
	{
		ArgumentNullException.ThrowIfNull(reader);
		ArgumentNullException.ThrowIfNull(resolver);
		ArgumentNullException.ThrowIfNull(projectDirectory);
		ArgumentNullException.ThrowIfNull(projectFilePath);
		cancellationToken.ThrowIfCancellationRequested();
		string? firstLineRaw = await ReadLineAsync(reader, cancellationToken).ConfigureAwait(false);
		string? versionLine = firstLineRaw;
		bool hadHashHeader = versionLine?.StartsWith(CacheFormat.HashHeaderPrefix, StringComparison.Ordinal) == true;
		if (hadHashHeader)
			versionLine = await ReadLineAsync(reader, cancellationToken).ConfigureAwait(false);
		if (!TryParseMajorVersion(versionLine, out int fileMajorVersion) || fileMajorVersion != CurrentMajorVersion)
		{
			System.Diagnostics.Trace.TraceWarning(
				$"[lscache-diag] Unsupported cache version for {projectFilePath}: first-raw='{firstLineRaw ?? "<null>"}' " +
				$"(len={firstLineRaw?.Length ?? -1}) hadHashHeader={hadHashHeader} version-line='{versionLine ?? "<null>"}' " +
				$"parsedMajor={fileMajorVersion} expectedMajor={CurrentMajorVersion}");
			return [];
		}

		if (versionLine != CacheFormat.VersionHeader)
		{
			System.Diagnostics.Trace.TraceInformation(
				$"[lscache] Reading a cache written by a different minor version for {projectFilePath}: " +
				$"file-version='{versionLine}' reader-version='{CacheFormat.VersionHeader}'. Major matches; unrecognized additive data is ignored.");
		}

		bool authoritativeProjectReferenceDefaults = HasAuthoritativeProjectReferenceDefaults(versionLine!);
		List<SliceBuilder> builders = [];
		SliceBuilder? current = null;
		string? section = null;
		string? declaredProjectFilePath = null;
		while (await ReadLineAsync(reader, cancellationToken).ConfigureAwait(false) is string line)
		{
			if (line.Length == 0 || line[0] == CacheFormat.CommentChar)
				continue;
			if (line == CacheFormat.SliceSeparator)
			{
				if (current is not null)
					builders.Add(current);
				current = null;
				section = null;
				continue;
			}

			if (section is null && line.StartsWith(CacheFormat.ProjectHeaderPrefix, StringComparison.Ordinal))
			{
				RecordProjectPath(line[CacheFormat.ProjectHeaderPrefix.Length..]);
				continue;
			}

			if (line[0] == '[' && line[^1] == ']')
			{
				section = line[1..^1];
				if (section == CacheFormat.Sections.Project)
					current ??= new(resolver, projectDirectory, stringPool, authoritativeProjectReferenceDefaults, cancellationToken);
				else if (section == CacheFormat.Sections.FrameworkAnalyzerReferences && current is not null)
					current.FrameworkAnalyzerReferences ??= new(StringComparer.OrdinalIgnoreCase);
				continue;
			}

			current ??= new(resolver, projectDirectory, stringPool, authoritativeProjectReferenceDefaults, cancellationToken);
			if (GetSectionLines(current, section) is List<string> sectionLines)
			{
				sectionLines.Add(line);
				continue;
			}

			switch (section)
			{
				case CacheFormat.Sections.Project:
					if (line.StartsWith(CacheFormat.ProjectHeaderPrefix, StringComparison.Ordinal))
						RecordProjectPath(line[CacheFormat.ProjectHeaderPrefix.Length..]);
					else if (line.StartsWith(CacheFormat.LanguagePrefix, StringComparison.Ordinal))
						current.LanguageName = line[CacheFormat.LanguagePrefix.Length..];
					else if (line == CacheFormat.PrimaryMarker)
						current.IsPrimary = true;
					else if (line == CacheFormat.LastDtbSucceededMarker)
						current.LastDesignTimeBuildSucceeded = true;
					break;
				case CacheFormat.Sections.SliceDimensions:
					current.AddKeyValue(current.SliceDimensions, line, resolveValue: false);
					break;
				case CacheFormat.Sections.Properties:
					current.AddKeyValue(current.Properties, line, resolveValue: true);
					break;
				case CacheFormat.Sections.CommandLineArguments:
					current.CommandLineArguments.Add(current.Pool(resolver.MakeAbsolute(line, projectDirectory)));
					break;
				case CacheFormat.Sections.FrameworkAnalyzerReferences:
					if (FrameworkAnalyzerSelection.IsFingerprintLine(line))
						current.FrameworkAnalyzerFingerprints.Add(line);
					else
						current.FrameworkAnalyzerReferences!.Add(line);
					break;
				case CacheFormat.Sections.Capabilities:
					current.Capabilities.Add(current.Pool(line));
					break;
			}
		}

		if (current is not null)
			builders.Add(current);
		cancellationToken.ThrowIfCancellationRequested();
		SliceBuilder? shared = PushSharedFrameworkPacksIntoSlices(builders);
		string sliceProjectFilePath = declaredProjectFilePath ?? projectFilePath;
		CachedSliceData? sharedSlice = shared?.Build(sliceProjectFilePath);
		if (shared is not null)
		{
			foreach (SliceBuilder builder in builders.Where(builder => !ReferenceEquals(builder, shared) && builder.SliceDimensions.Count > 0))
			{
				builder.InheritedExplicitMetadataReferenceNames = shared.ExplicitMetadataReferenceNames;
				builder.InheritedExplicitAnalyzerReferenceNames = shared.ExplicitAnalyzerReferenceNames;
			}
		}

		ImmutableArray<CachedSliceData> slices =
		[
			.. builders.Select(builder => ReferenceEquals(builder, shared) ? sharedSlice! : builder.Build(sliceProjectFilePath)),
		];
		cancellationToken.ThrowIfCancellationRequested();
		if (expectedProjectFilePath is not null
			&& (declaredProjectFilePath is null
				|| !string.Equals(declaredProjectFilePath, expectedProjectFilePath, StringComparisons.Paths)))
		{
			System.Diagnostics.Trace.TraceWarning(
				$"[lscache-diag] Declared project path mismatch: declared='{declaredProjectFilePath ?? "<null>"}' " +
				$"expected='{expectedProjectFilePath}' projectFilePath='{projectFilePath}' projectDirectory='{projectDirectory}' slices.Count={slices.Length}");
			return [];
		}

		if (slices.Length > 0)
		{
			System.Diagnostics.Trace.TraceInformation(
				$"[lscache-diag] Read {slices.Length} slice(s) for {projectFilePath} " +
				$"(declared='{declaredProjectFilePath ?? "<null>"}', expected='{expectedProjectFilePath ?? "<null>"}')");
		}
		else
		{
			System.Diagnostics.Trace.TraceWarning(
				$"[lscache-diag] Read 0 slices for {projectFilePath} despite passing header check " +
				$"(declared='{declaredProjectFilePath ?? "<null>"}', expected='{expectedProjectFilePath ?? "<null>"}')");
		}

		cancellationToken.ThrowIfCancellationRequested();
		return slices;
		void RecordProjectPath(string value)
		{
			if (declaredProjectFilePath is not null)
				return;
			string nativeValue = value.Replace('/', Path.DirectorySeparatorChar);
			declaredProjectFilePath = Path.IsPathRooted(nativeValue)
				? Path.GetFullPath(nativeValue)
				: value.StartsWith(PathSentinels.Path, StringComparison.Ordinal)
					? resolver.MakeAbsolute(value, projectDirectory)
					: resolver.ToAbsolute(value, projectDirectory);
		}
	}

	private static List<string>? GetSectionLines(SliceBuilder builder, string? section)
		=> section switch
		{
			CacheFormat.Sections.SourceFiles => builder.SourceFileLines,
			CacheFormat.Sections.MetadataReferences => builder.MetadataReferenceLines,
			CacheFormat.Sections.AnalyzerReferences => builder.AnalyzerReferenceLines,
			CacheFormat.Sections.FrameworkPacks => builder.FrameworkPacks,
			CacheFormat.Sections.SdkAnalyzerPacks => builder.SdkAnalyzerPacks,
			CacheFormat.Sections.SdkAnalyzerConfigPolicy => builder.SdkAnalyzerConfigPolicy,
			CacheFormat.Sections.AnalyzerConfigFiles => builder.AnalyzerConfigFileLines,
			CacheFormat.Sections.AdditionalFiles => builder.AdditionalFileLines,
			CacheFormat.Sections.EmbeddedResources => builder.EmbeddedResourceLines,
			CacheFormat.Sections.ProjectReferences => builder.ProjectReferenceLines,
			_ => null,
		};

	internal static List<(string Path, Dictionary<string, string>? Metadata)> ExpandCompressedPaths(
		List<string> lines,
		CancellationToken cancellationToken)
	{
		List<(string Path, Dictionary<string, string>? Metadata)> result = [];
		Stack<(int Indent, string Prefix)> prefixes = new();
		foreach (string line in lines)
		{
			cancellationToken.ThrowIfCancellationRequested();
			int indent = 0;
			while (indent < line.Length && line[indent] == ' ')
				indent++;
			string content = line[indent..];
			if (content.StartsWith('@'))
			{
				if (result.Count > 0)
				{
					var entry = result[^1];
					entry.Metadata ??= [];
					int equals = content.IndexOf('=');
					entry.Metadata[equals > 1 ? content[1..equals] : content[1..]] = equals > 1 ? content[(equals + 1)..] : "";
					result[^1] = entry;
				}

				continue;
			}

			while (prefixes.TryPeek(out (int Indent, string Prefix) prefix) && prefix.Indent >= indent)
				prefixes.Pop();
			string parent = prefixes.TryPeek(out (int Indent, string Prefix) parentPrefix) ? parentPrefix.Prefix : "";
			if (content.EndsWith('/'))
				prefixes.Push((indent, parent + content));
			else
				result.Add((parent + content, null));
		}

		return result;
	}

	internal static ImmutableArray<string> DeriveFolderNamesFromPortablePath(string portablePath)
	{
		if (portablePath.Length == 0 || portablePath[0] == '<' || portablePath.StartsWith("../", StringComparison.Ordinal))
			return [];
		int slash = portablePath.LastIndexOf('/');
		return slash < 0 ? [] : [.. portablePath[..slash].Split('/')];
	}

	private static async ValueTask<string?> ReadLineAsync(TextReader reader, CancellationToken cancellationToken)
	{
		string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
		cancellationToken.ThrowIfCancellationRequested();
		return line;
	}

	private static bool IsRecoverableCacheReadException(Exception ex)
		=> ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or NotSupportedException or InvalidOperationException;

	private static int ParseMajorVersionOrThrow(string versionHeader)
		=> TryParseMajorVersion(versionHeader, out int major)
			? major
			: throw new InvalidOperationException(
				$"CacheFormat.VersionHeader '{versionHeader}' is not a valid 'version=<major>[.<minor>]' header.");

	private static bool HasAuthoritativeProjectReferenceDefaults(string versionHeader)
	{
		ReadOnlySpan<char> value = versionHeader.AsSpan(VersionLinePrefix.Length);
		int dot = value.IndexOf('.');
		return dot >= 0
			&& int.TryParse(value[(dot + 1)..], out int minor)
			&& minor >= ProjectReferenceMetadataMinorVersion;
	}

	private static SliceBuilder? PushSharedFrameworkPacksIntoSlices(List<SliceBuilder> builders)
	{
		SliceBuilder? shared = builders.FirstOrDefault(static builder => builder.SliceDimensions.Count == 0);
		if (shared is null || !builders.Any(static builder => builder.SliceDimensions.Count > 0))
			return null;
		foreach (SliceBuilder builder in builders.Where(static builder => builder.SliceDimensions.Count > 0))
		{
			builder.InheritedCommandLineArguments = shared.CommandLineArguments;
			builder.FrameworkPacks = [.. shared.FrameworkPacks.Concat(builder.FrameworkPacks).Distinct(StringComparer.OrdinalIgnoreCase)];
			if (shared.FrameworkAnalyzerReferences is not null)
			{
				builder.FrameworkAnalyzerReferences ??= new(StringComparer.OrdinalIgnoreCase);
				builder.FrameworkAnalyzerReferences.UnionWith(shared.FrameworkAnalyzerReferences);
				builder.FrameworkAnalyzerFingerprints.AddRange(shared.FrameworkAnalyzerFingerprints);
			}
		}

		shared.FrameworkPacks.Clear();
		shared.FrameworkAnalyzerReferences = null;
		shared.FrameworkAnalyzerFingerprints.Clear();
		return shared;
	}

	private sealed class SliceBuilder(
		CachePathResolver resolver,
		string projectDirectory,
		StringPool? stringPool,
		bool authoritativeProjectReferenceDefaults,
		CancellationToken cancellationToken)
	{
		public string LanguageName = "";
		public bool IsPrimary, LastDesignTimeBuildSucceeded;
		public Dictionary<string, string> SliceDimensions = [], Properties = [];
		public List<string> CommandLineArguments = [];
		public List<string> SourceFileLines = [], AdditionalFileLines = [], EmbeddedResourceLines = [];
		public List<string> MetadataReferenceLines = [], AnalyzerReferenceLines = [], ProjectReferenceLines = [];
		public List<string> AnalyzerConfigFileLines = [];
		public List<string> FrameworkPacks = [], SdkAnalyzerPacks = [], SdkAnalyzerConfigPolicy = [];
		public HashSet<string>? FrameworkAnalyzerReferences;
		public List<string> FrameworkAnalyzerFingerprints = [];
		public List<string> Capabilities = [];
		public List<string>? InheritedCommandLineArguments;
		public HashSet<string> ExplicitMetadataReferenceNames = new(StringComparer.OrdinalIgnoreCase), ExplicitAnalyzerReferenceNames = new(StringComparer.OrdinalIgnoreCase);
		public HashSet<string>? InheritedExplicitMetadataReferenceNames;
		public HashSet<string>? InheritedExplicitAnalyzerReferenceNames;

		public string Pool(string value) => stringPool?.GetOrAdd(value) ?? value;

		public void AddKeyValue(Dictionary<string, string> values, string line, bool resolveValue)
		{
			int equals = line.IndexOf('=');
			if (equals <= 0)
				return;
			string value = line[(equals + 1)..];
			values[this.Pool(line[..equals])] = this.Pool(resolveValue ? resolver.MakeAbsolute(value, projectDirectory) : value);
		}

		public CachedSliceData Build(string projectFilePath)
		{
			(ImmutableArray<string> managed, ImmutableArray<string> frameworkAnalyzers) = this.ExpandFrameworkPacks(projectFilePath);
			ImmutableArray<string> analyzers = frameworkAnalyzers.AddRange(this.ExpandSdkAnalyzerPacks());
			return new()
			{
				LanguageName = this.LanguageName,
				ProjectFilePath = projectFilePath,
				SliceDimensions = this.SliceDimensions.ToImmutableDictionary(),
				CommandLineArguments = [.. this.CommandLineArguments],
				SourceFiles = this.ConvertPaths(this.SourceFileLines, static (path, metadata) => new CachedSourceFile
				{
					FilePath = path,
					Link = Metadata(metadata, "link") is { Length: > 0 } link ? link : null,
				}),
				MetadataReferences = this.BuildMetadataReferences(managed),
				AnalyzerReferences = this.BuildAnalyzerReferences(analyzers),
				AnalyzerConfigFiles = this.BuildAnalyzerConfigFiles(),
				AdditionalFiles = this.BuildSimplePaths(this.AdditionalFileLines),
				EmbeddedResources = this.ConvertPaths(this.EmbeddedResourceLines, static (path, metadata) => new CachedEmbeddedResource
				{
					FilePath = path,
					Generator = Metadata(metadata, ProjectItems.EmbeddedResource.Generator),
					LastGenOutput = Metadata(metadata, ProjectItems.EmbeddedResource.LastGenOutput),
					CustomToolNamespace = Metadata(metadata, ProjectItems.EmbeddedResource.CustomToolNamespace),
					StronglyTypedLanguage = Metadata(metadata, ProjectItems.EmbeddedResource.StronglyTypedLanguage),
				}),
				ProjectReferences = this.ConvertPaths(this.ProjectReferenceLines, (path, metadata) => new CachedProjectReference
				{
					FilePath = path,
					ReferenceOutputAssembly = Metadata(metadata, ProjectItems.ProjectReference.ReferenceOutputAssembly) is string value
						? !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)
						: authoritativeProjectReferenceDefaults ? true : null,
				}),
				Capabilities = [.. this.Capabilities],
				Properties = this.Properties.ToImmutableDictionary(),
				IsPrimary = this.IsPrimary,
				LastDesignTimeBuildSucceeded = this.LastDesignTimeBuildSucceeded,
			};
		}

		private (ImmutableArray<string> Managed, ImmutableArray<string> Analyzers) ExpandFrameworkPacks(string projectFilePath)
		{
			if (this.FrameworkPacks.Count == 0)
				return ([], []);
			string? targetFramework = this.GetTargetFramework();
			IEnumerable<string> commandLine = this.InheritedCommandLineArguments is null
				? this.CommandLineArguments
				: this.InheritedCommandLineArguments.Concat(this.CommandLineArguments);
			string? interceptorsNamespaces = FrameworkAnalyzerSelection.GetInterceptorsNamespaces(commandLine);
			HashSet<string>? allowList = this.GetCurrentFrameworkAnalyzerAllowList(interceptorsNamespaces, projectFilePath, targetFramework);
			ImmutableArray<string>.Builder managed = ImmutableArray.CreateBuilder<string>();
			ImmutableArray<string>.Builder analyzers = ImmutableArray.CreateBuilder<string>();
			foreach (string packName in this.FrameworkPacks)
			{
				cancellationToken.ThrowIfCancellationRequested();
				if (string.IsNullOrWhiteSpace(packName))
					continue;
				string? packDirectory = resolver.FindRefPackDirectory(packName, targetFramework)
					?? resolver.FindNuGetFrameworkPackDirectory(packName, targetFramework);
				if (packDirectory is null)
					continue;
				FrameworkListExpander.ExpansionResult expansion = FrameworkListExpander.Expand(packDirectory, cancellationToken);
				managed.AddRange(expansion.ManagedAssemblyPaths);
				foreach (string analyzer in expansion.AnalyzerCsPaths)
				{
					string fileName = Path.GetFileName(analyzer);
					if (allowList?.Contains(packName + "/" + fileName)
						?? FrameworkAnalyzerSelection.IsPermittedByInterceptorsNamespaces(fileName, interceptorsNamespaces))
					{
						analyzers.Add(analyzer);
					}
				}
			}

			return (managed.ToImmutable(), analyzers.ToImmutable());
		}

		private HashSet<string>? GetCurrentFrameworkAnalyzerAllowList(
			string? interceptorsNamespaces,
			string projectFilePath,
			string? targetFramework)
		{
			if (this.FrameworkAnalyzerReferences is null)
				return null;
			HashSet<string> expected = new(
				FrameworkAnalyzerSelection.GetFingerprintLines(interceptorsNamespaces, this.FrameworkPacks),
				StringComparer.Ordinal);
			if (expected.SetEquals(this.FrameworkAnalyzerFingerprints))
				return this.FrameworkAnalyzerReferences;
			System.Diagnostics.Trace.TraceInformation(
				$"[lscache] Ignoring stale [{CacheFormat.Sections.FrameworkAnalyzerReferences}] for {projectFilePath} ({targetFramework ?? "<none>"}): " +
				$"recorded '{string.Join("|", this.FrameworkAnalyzerFingerprints)}' current '{string.Join("|", expected)}'. " +
				"Filtering framework analyzers by InterceptorsNamespaces instead.");
			return null;
		}

		private ImmutableArray<string> ExpandSdkAnalyzerPacks()
		{
			ImmutableArray<string>.Builder result = ImmutableArray.CreateBuilder<string>();
			string? targetFramework = this.GetTargetFramework();
			foreach (string packageId in this.SdkAnalyzerPacks)
			{
				if (string.IsNullOrWhiteSpace(packageId)
					|| resolver.FindSdkAnalyzerPackDirectory(packageId, targetFramework) is not string packageDirectory)
				{
					continue;
				}

				string analyzerDirectory = Path.Join(packageDirectory, "analyzers", "dotnet", "cs");
				if (!Directory.Exists(analyzerDirectory))
					continue;
				foreach (string path in Directory.EnumerateFiles(analyzerDirectory, "*.dll", SearchOption.AllDirectories)
					.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
				{
					cancellationToken.ThrowIfCancellationRequested();
					result.Add(this.Pool(path));
				}
			}

			return result.ToImmutable();
		}

		private ImmutableArray<string> BuildAnalyzerConfigFiles()
		{
			ImmutableArray<string> explicitFiles = this.BuildSimplePaths(this.AnalyzerConfigFileLines);
			if (this.SdkAnalyzerConfigPolicy.Count == 0)
				return explicitFiles;
			if (!resolver.IsNetSdkBound)
			{
				System.Diagnostics.Trace.TraceWarning(
					$"[lscache] Skipping SDK analyzer config policy entries in {projectDirectory} — no SDK binding supplied. " +
					"SDK-shipped analyzer configs will be missing until SDK info is available.");
				return explicitFiles;
			}

			return
			[
				.. explicitFiles,
				.. this.SdkAnalyzerConfigPolicy.SelectMany(policy => resolver.ResolveSdkAnalyzerConfigPolicy(policy, this.GetTargetFramework())).Select(this.Pool),
			];
		}

		private ImmutableArray<string> BuildAnalyzerReferences(ImmutableArray<string> packReferences)
		{
			ImmutableArray<string> explicitReferences = this.BuildSimplePaths(this.AnalyzerReferenceLines);
			return this.AddPackEntries(
				explicitReferences,
				packReferences,
				static path => path,
				this.Pool,
				this.InheritedExplicitAnalyzerReferenceNames,
				out this.ExplicitAnalyzerReferenceNames);
		}

		private ImmutableArray<CachedMetadataReference> BuildMetadataReferences(ImmutableArray<string> packReferences)
		{
			bool warnedMissingNetFx = false;
			List<CachedMetadataReference> explicitReferences = [];
			foreach ((string portablePath, Dictionary<string, string>? metadata) in ExpandCompressedPaths(this.MetadataReferenceLines, cancellationToken))
			{
				cancellationToken.ThrowIfCancellationRequested();
				string? path;
				if (resolver.TryResolveNetFrameworkReferenceAssemblyPath(portablePath, out string? netFxPath))
				{
					if (netFxPath is null)
					{
						if (!warnedMissingNetFx)
						{
							System.Diagnostics.Trace.TraceWarning(
								$"[lscache] Skipping <NETFXREF> metadata reference(s) in {projectDirectory} because no matching .NET Framework reference assemblies were found.");
							warnedMissingNetFx = true;
						}

						continue;
					}

					path = netFxPath;
				}
				else
				{
					path = resolver.ToAbsolute(portablePath, projectDirectory);
				}

				string? aliases = Metadata(metadata, ProjectItems.MetadataReference.Aliases);
				explicitReferences.Add(new()
				{
					FilePath = this.Pool(path),
					Aliases = string.IsNullOrEmpty(aliases) ? [] : [.. aliases.Split(',').Select(this.Pool)],
					EmbedInteropTypes = metadata?.ContainsKey(ProjectItems.MetadataReference.EmbedInteropTypes) == true,
				});
			}

			return this.AddPackEntries(
				[.. explicitReferences],
				packReferences,
				static reference => reference.FilePath,
				path => new CachedMetadataReference { FilePath = this.Pool(path), Aliases = [], EmbedInteropTypes = false },
				this.InheritedExplicitMetadataReferenceNames,
				out this.ExplicitMetadataReferenceNames);
		}

		private ImmutableArray<T> AddPackEntries<T>(
			ImmutableArray<T> explicitEntries,
			ImmutableArray<string> packPaths,
			Func<T, string> getPath,
			Func<string, T> create,
			HashSet<string>? inheritedNames,
			out HashSet<string> explicitNames)
		{
			explicitNames = new(explicitEntries.Select(entry => Path.GetFileName(getPath(entry))), StringComparer.OrdinalIgnoreCase);
			if (packPaths.IsDefaultOrEmpty)
				return explicitEntries;
			HashSet<string> conflicts = inheritedNames is null
				? explicitNames
				: new(explicitNames, StringComparer.OrdinalIgnoreCase);
			if (inheritedNames is not null)
				conflicts.UnionWith(inheritedNames);
			return
			[
				.. explicitEntries,
				.. packPaths.Where(path => !conflicts.Contains(Path.GetFileName(path))).Select(create),
			];
		}

		private ImmutableArray<string> BuildSimplePaths(List<string> lines)
			=> this.ConvertPaths(lines, static (path, _) => path, filterNetSdk: true);

		private ImmutableArray<T> ConvertPaths<T>(
			List<string> lines,
			Func<string, Dictionary<string, string>?, T> convert,
			bool filterNetSdk = false)
		{
			if (lines.Count == 0)
				return [];
			bool warned = false;
			ImmutableArray<T>.Builder result = ImmutableArray.CreateBuilder<T>();
			foreach ((string portablePath, Dictionary<string, string>? metadata) in ExpandCompressedPaths(lines, cancellationToken))
			{
				if (filterNetSdk && !resolver.IsNetSdkBound && portablePath.StartsWith(PathSentinels.NetSdk, StringComparison.Ordinal))
				{
					if (!warned)
					{
						System.Diagnostics.Trace.TraceWarning(
							$"[lscache] Skipping <NETSDK> path(s) in {projectDirectory} — no SDK binding supplied. " +
							"SDK-shipped analyzers and configs will be missing until SDK info is available.");
						warned = true;
					}

					continue;
				}

				cancellationToken.ThrowIfCancellationRequested();
				result.Add(convert(this.Pool(resolver.ToAbsolute(portablePath, projectDirectory)), metadata));
			}

			return result.ToImmutable();
		}

		private string? GetTargetFramework()
			=> this.SliceDimensions.GetValueOrDefault(ProjectProperties.TargetFramework)
				?? this.Properties.GetValueOrDefault(ProjectProperties.TargetFramework);

		private static string? Metadata(Dictionary<string, string>? metadata, string name)
			=> metadata?.GetValueOrDefault(name);
	}
}

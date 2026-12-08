// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData.Tasks;

internal static class ProjectDataMerger
{
	private static readonly int CurrentMajorVersion =
		ForwardCompat.TryReadVersionHeader(CacheFormat.VersionHeader, out int major, out _) ? major : 2;

	private static readonly string[] ListSectionNames =
	[
		"commandLineArguments",
		"sourceFiles",
		"frameworkPacks",
		"frameworkAnalyzerReferences",
		"metadataReferences",
		"sdkAnalyzerPacks",
		"analyzerReferences",
		"sdkAnalyzerConfigPolicy",
		"analyzerConfigFiles",
		"additionalFiles",
		"embeddedResources",
		"projectReferences",
		"capabilities",
	];

	private static readonly HashSet<string> IndentedSections =
	[
		"sourceFiles",
		"metadataReferences",
		"analyzerReferences",
		"analyzerConfigFiles",
		"additionalFiles",
		"embeddedResources",
		"projectReferences",
	];

	public static int Merge(string outputPath, string sliceGlob, string? targetFrameworks = null)
		=> Merge(outputPath, FindSlices(sliceGlob), targetFrameworks);

	public static int Merge(string outputPath, IEnumerable<string> sliceFiles,
		string? targetFrameworks = null,
		bool preserveExistingSlices = false,
		string? tempDirectory = null)
		=> Merge(outputPath, sliceFiles, [], targetFrameworks, preserveExistingSlices, tempDirectory);

	internal static int Merge(string outputPath, IEnumerable<string> preferredSliceFiles,
		IEnumerable<string> discoveredSliceFiles,
		string? targetFrameworks = null,
		bool preserveExistingSlices = false,
		string? tempDirectory = null)
	{
		List<SliceData> slices = LoadSlices(preferredSliceFiles, discoveredSliceFiles, targetFrameworks);
		if (slices.Count == 0)
			return 0;
		int currentSliceCount = slices.Count;
		if (preserveExistingSlices)
			AddPreservedExistingSlices(outputPath, slices);
		ProjectDataWriter.AtomicWriteStreamed(outputPath, writer => WriteMergedContent(writer, slices, targetFrameworks),
			tempDirectory);
		return currentSliceCount;
	}

	private static List<SliceData> LoadSlices(IEnumerable<string> preferredSliceFiles, IEnumerable<string> discoveredSliceFiles,
		string? targetFrameworks)
	{
		var seen = new HashSet<string>(StringComparers.Paths);
		List<string> frameworks = GetTargetFrameworks(targetFrameworks);
		HashSet<string>? allowedFrameworks = frameworks.Count == 0
			? null
			: new(frameworks, StringComparer.OrdinalIgnoreCase);
		return Read(preferredSliceFiles, isPreferred: true)
			.Concat(Read(discoveredSliceFiles, isPreferred: false))
			.Where(candidate => allowedFrameworks is null || allowedFrameworks.Contains(GetTargetFramework(candidate.Slice) ?? string.Empty))
			.GroupBy(candidate => GetSliceIdentity(candidate.Slice) ?? candidate.Path, StringComparer.OrdinalIgnoreCase)
			.Select(SelectCurrent)
			.OrderBy(candidate =>
			{
				int index = frameworks.FindIndex(framework =>
					string.Equals(framework, GetTargetFramework(candidate.Slice), StringComparison.OrdinalIgnoreCase));
				return index < 0 ? frameworks.Count : index;
			})
			.ThenBy(candidate => GetSliceIdentity(candidate.Slice), StringComparer.OrdinalIgnoreCase)
			.Select(static candidate => candidate.Slice)
			.ToList();
		IEnumerable<SliceCandidate> Read(IEnumerable<string> files, bool isPreferred)
		{
			foreach (string file in files.Where(static path => !string.IsNullOrWhiteSpace(path)).OrderBy(static path => path, StringComparers.Paths))
			{
				string path = Path.GetFullPath(file);
				if (seen.Add(path))
					yield return new(path, isPreferred, ParseSlice(File.ReadAllText(path)));
			}
		}

		static SliceCandidate SelectCurrent(IGrouping<string, SliceCandidate> candidates)
		{
			SliceCandidate? preferred = candidates
				.Where(static candidate => candidate.IsPreferred)
				.OrderBy(static candidate => candidate.Path, StringComparers.Paths)
				.FirstOrDefault();
			if (preferred is not null)
				return preferred;
			SliceCandidate[] discovered = candidates.ToArray();
			return discovered.Length == 1
				? discovered[0]
				: throw new InvalidOperationException(
					$"Multiple fallback ProjectData slices matched '{candidates.Key}': {string.Join("; ", discovered.Select(static candidate => candidate.Path))}");
		}
	}

	private static void AddPreservedExistingSlices(string outputPath, List<SliceData> slices)
	{
		if (!File.Exists(outputPath))
			return;
		string content = File.ReadAllText(outputPath);
		if (!ForwardCompat.TryReadVersionHeader(content, out int major, out _) || major != CurrentMajorVersion)
			return;
		var identities = new HashSet<string>(slices.Select(GetSliceIdentity).OfType<string>(), StringComparer.OrdinalIgnoreCase);
		foreach (SliceData slice in ParseMergedContent(content))
		{
			string? identity = GetSliceIdentity(slice);
			if (identity is not null && identities.Add(identity))
				slices.Add(slice);
		}
	}

	internal static List<string> FindSlices(string sliceGlob)
	{
		int recursiveMarker = sliceGlob.IndexOf("**", StringComparison.Ordinal);
		string directory = recursiveMarker < 0
			? Path.GetDirectoryName(sliceGlob) ?? "."
			: sliceGlob[..recursiveMarker].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		string pattern = recursiveMarker < 0
			? Path.GetFileName(sliceGlob)
			: sliceGlob[(recursiveMarker + 2)..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
		if (directory.Length == 0)
			directory = ".";
		if (pattern.Length == 0)
			pattern = "*";
		if (!Directory.Exists(directory))
			return [];
		return Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories)
			.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)
			.ToList();
	}

	internal static void WriteMergedContent(TextWriter writer, List<SliceData> slices, string? targetFrameworks = null)
	{
		WriteBanner(writer);
		StampPrimarySlice(slices, targetFrameworks);
		if (slices.Count == 1)
		{
			SliceData slice = slices[0];
			writer.WriteLine();
			WriteProjectSection(writer, slice.ProjectLines);
			WriteSection(writer, CacheFormat.Sections.Properties, slice.Properties);
			foreach (string section in ListSectionNames)
				WriteSection(writer, section, slice.ListSections.GetValueOrDefault(section) ?? []);
			return;
		}

		List<string> sharedProject = Intersect(slices.Select(static slice => slice.ProjectLines));
		List<string> sharedProperties = Intersect(slices.Select(static slice => slice.Properties));
		Dictionary<string, List<string>> sharedSections = ListSectionNames.ToDictionary(static section => section, section => IntersectSection(slices, section),
			StringComparer.Ordinal);
		bool hasFrameworkAnalyzerReferences = slices.Any(static slice =>
			slice.ListSections.ContainsKey(CacheFormat.Sections.FrameworkAnalyzerReferences));
		if (hasFrameworkAnalyzerReferences)
		{
			bool hoistFrameworkSections =
				AllSlicesHaveSameSection(slices, CacheFormat.Sections.FrameworkPacks)
				&& AllSlicesHaveSameSection(slices, CacheFormat.Sections.FrameworkAnalyzerReferences);
			foreach (string section in new[]
			{
				CacheFormat.Sections.FrameworkPacks,
				CacheFormat.Sections.FrameworkAnalyzerReferences,
			})
			{
				sharedSections[section] = hoistFrameworkSections
					? slices[0].ListSections.GetValueOrDefault(section) ?? []
					: [];
			}
		}

		writer.WriteLine();
		WriteProjectSection(writer, sharedProject);
		WriteSection(writer, CacheFormat.Sections.Properties, sharedProperties);
		foreach (string section in ListSectionNames)
			WriteSection(writer, section, sharedSections[section]);
		var sharedProjectSet = new HashSet<string>(sharedProject, StringComparer.Ordinal);
		var sharedPropertySet = new HashSet<string>(sharedProperties, StringComparer.Ordinal);
		foreach (SliceData slice in slices)
		{
			writer.WriteLine();
			writer.WriteLine(CacheFormat.SliceSeparator);
			writer.WriteLine();
			WriteProjectSection(writer, slice.ProjectLines.Where(line => !sharedProjectSet.Contains(line)), slice.IsPrimary);
			WriteSection(writer, CacheFormat.Sections.SliceDimensions, slice.SliceDimensions);
			WriteSection(writer, CacheFormat.Sections.Properties, slice.Properties.Where(line => !sharedPropertySet.Contains(line)));
			foreach (string section in ListSectionNames)
				WriteSection(writer, section, ExceptShared(section, slice.ListSections.GetValueOrDefault(section) ?? [], sharedSections[section]));
		}
	}

	private static void WriteSection(TextWriter writer, string section, IEnumerable<string> lines)
	{
		List<string> content = lines.ToList();
		if (content.Count == 0)
			return;
		writer.WriteLine();
		writer.WriteLine(CacheFormat.SectionHeader(section));
		foreach (string line in content)
			writer.WriteLine(line);
	}

	private static void WriteProjectSection(TextWriter writer, IEnumerable<string> projectLines, bool isPrimary = false)
	{
		List<string> lines = projectLines.ToList();
		writer.WriteLine(CacheFormat.SectionHeader(CacheFormat.Sections.Project));
		foreach (string line in lines.Where(static line => line.StartsWith(CacheFormat.ProjectHeaderPrefix, StringComparison.Ordinal)))
			writer.WriteLine(line);
		writer.WriteLine($"{CacheFormat.LanguagePrefix}C#");
		if (isPrimary)
			writer.WriteLine(CacheFormat.PrimaryMarker);
		foreach (string line in lines.Where(static line => !line.StartsWith(CacheFormat.ProjectHeaderPrefix, StringComparison.Ordinal)))
			writer.WriteLine(line);
	}

	private static List<string> IntersectSection(List<SliceData> slices, string section)
	{
		IEnumerable<List<string>> lists = slices.Select(slice => slice.ListSections.GetValueOrDefault(section) ?? []);
		if (!IndentedSections.Contains(section))
			return Intersect(lists);
		return Intersect(lists.Select(GroupByIndentation), static group => string.Join("\n", group))
			.SelectMany(static group => group)
			.ToList();
	}

	private static IEnumerable<string> ExceptShared(string section, List<string> lines, List<string> shared)
	{
		if (!IndentedSections.Contains(section))
		{
			var sharedLines = new HashSet<string>(shared, StringComparer.Ordinal);
			return lines.Where(line => !sharedLines.Contains(line));
		}

		var sharedGroups = new HashSet<string>(GroupByIndentation(shared).Select(static group => string.Join("\n", group)),
			StringComparer.Ordinal);
		return GroupByIndentation(lines)
			.Where(group => !sharedGroups.Contains(string.Join("\n", group)))
			.SelectMany(static group => group);
	}

	private static List<T> Intersect<T>(IEnumerable<IEnumerable<T>> sequences, Func<T, string>? getKey = null)
	{
		List<List<T>> lists = sequences.Select(static sequence => sequence.ToList()).ToList();
		if (lists.Count == 0)
			return [];
		getKey ??= static value => (string)(object)value!;
		List<HashSet<string>> sets = lists.Skip(1)
			.Select(list => new HashSet<string>(list.Select(getKey), StringComparer.Ordinal))
			.ToList();
		return lists[0].Where(item => sets.All(set => set.Contains(getKey(item)))).ToList();
	}

	internal static List<List<string>> GroupByIndentation(List<string> lines)
	{
		var groups = new List<List<string>>();
		foreach (string line in lines)
		{
			if (groups.Count == 0 || line.Length == 0 || line[0] != ' ')
				groups.Add([]);
			groups[^1].Add(line);
		}

		return groups;
	}

	private static bool AllSlicesHaveSameSection(List<SliceData> slices, string section)
		=> slices.Skip(1).All(slice =>
		{
			List<string>? first = slices[0].ListSections.GetValueOrDefault(section);
			List<string>? current = slice.ListSections.GetValueOrDefault(section);
			return first is null ? current is null : current is not null && first.SequenceEqual(current);
		});

	private static void StampPrimarySlice(List<SliceData> slices, string? targetFrameworks)
	{
		foreach (SliceData slice in slices)
			slice.IsPrimary = false;
		List<string> frameworks = GetTargetFrameworks(targetFrameworks);
		SliceData? primary = frameworks
			.OrderBy(IsNetFrameworkTargetFramework)
			.Select(framework => slices.FirstOrDefault(slice => string.Equals(GetValue(slice.SliceDimensions, ProjectProperties.TargetFramework),
				framework,
				StringComparison.OrdinalIgnoreCase)))
			.FirstOrDefault(static slice => slice is not null)
			?? slices.FirstOrDefault(slice => !IsNetFrameworkTargetFramework(GetValue(slice.SliceDimensions, ProjectProperties.TargetFramework)));
		(primary ?? slices[0]).IsPrimary = true;
	}

	private static List<string> GetTargetFrameworks(string? targetFrameworks)
		=> targetFrameworks?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];

	private static bool IsNetFrameworkTargetFramework(string? targetFramework)
	{
		if (string.IsNullOrWhiteSpace(targetFramework))
			return false;
		string normalized = targetFramework.Trim();
		return normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase)
			&& normalized.Length is 5 or 6
			&& normalized[3] is >= '1' and <= '4'
			&& normalized[3..].All(static character => char.IsAsciiDigit(character));
	}

	internal static SliceData ParseSlice(string content)
	{
		var data = new SliceData();
		string? currentSection = null;
		List<string>? currentLines = null;
		foreach (string rawLine in content.Split('\n'))
		{
			string line = rawLine.TrimEnd('\r');
			if (line.Length == 0 || line[0] == CacheFormat.CommentChar || line.StartsWith("version=", StringComparison.Ordinal))
				continue;
			if (line[0] == '[' && line[^1] == ']')
			{
				currentSection = line[1..^1];
				currentLines = currentSection switch
				{
					CacheFormat.Sections.Project => data.ProjectLines,
					CacheFormat.Sections.SliceDimensions => data.SliceDimensions,
					CacheFormat.Sections.Properties => data.Properties,
					_ => data.ListSections[currentSection] = [],
				};
				continue;
			}

			if (currentSection == CacheFormat.Sections.Project)
			{
				if (line == CacheFormat.PrimaryMarker)
					data.IsPrimary = true;
				else if (!line.StartsWith(CacheFormat.LanguagePrefix, StringComparison.Ordinal))
					data.ProjectLines.Add(line);
			}
			else
			{
				currentLines?.Add(currentSection == CacheFormat.Sections.SdkAnalyzerConfigPolicy
					? ProjectDataWriter.CanonicalizeSdkAnalyzerConfigPolicyLine(line, GetValue(data.Properties, ProjectProperties.TargetFrameworkIdentifier),
						GetValue(data.Properties, ProjectProperties.TargetFrameworkVersion))
					: line);
			}
		}

		return data;
	}

	internal static List<SliceData> ParseMergedContent(string content)
	{
		List<string> segments = content.ReplaceLineEndings("\n")
			.Split($"\n{CacheFormat.SliceSeparator}\n", StringSplitOptions.None)
			.ToList();
		if (segments.Count == 1)
		{
			SliceData slice = ParseSlice(segments[0]);
			return slice.SliceDimensions.Count == 0 ? [] : [slice];
		}

		SliceData shared = ParseSlice(segments[0]);
		return segments.Skip(1)
			.Select(ParseSlice)
			.Where(static slice => slice.SliceDimensions.Count > 0)
			.Select(slice => CombineSlices(shared, slice))
			.ToList();
	}

	private static SliceData CombineSlices(SliceData shared, SliceData diff)
	{
		var combined = new SliceData { IsPrimary = diff.IsPrimary };
		combined.ProjectLines.AddRange(shared.ProjectLines.Concat(diff.ProjectLines));
		combined.SliceDimensions.AddRange(diff.SliceDimensions);
		combined.Properties.AddRange(shared.Properties.Concat(diff.Properties));
		foreach (string section in ListSectionNames)
		{
			List<string> lines = (shared.ListSections.GetValueOrDefault(section) ?? [])
				.Concat(diff.ListSections.GetValueOrDefault(section) ?? [])
				.ToList();
			if (lines.Count > 0)
				combined.ListSections[section] = lines;
		}

		return combined;
	}

	private static string? GetSliceIdentity(SliceData slice)
		=> slice.SliceDimensions.Count == 0
			? null
			: string.Join("\n", slice.SliceDimensions.OrderBy(static line => line, StringComparer.OrdinalIgnoreCase));

	private static string? GetTargetFramework(SliceData slice)
		=> GetValue(slice.SliceDimensions, ProjectProperties.TargetFramework)
			?? GetValue(slice.Properties, ProjectProperties.TargetFramework);

	private static string? GetValue(IEnumerable<string> lines, string name)
	{
		string prefix = name + "=";
		return lines.FirstOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal))?[prefix.Length..];
	}

	private static void WriteBanner(TextWriter writer)
	{
		writer.WriteLine(CacheFormat.VersionHeader);
		writer.WriteLine();
		writer.WriteLine("# This file caches language service data to improve the performance of C# Dev Kit.");
		writer.WriteLine("# It is not intended for manual editing. It can safely be deleted and will be");
		writer.WriteLine("# regenerated automatically. For more information, see https://aka.ms/lscache");
		writer.WriteLine("#");
		writer.WriteLine("# To control where cache files are stored, use the following VS Code setting:");
		writer.WriteLine("#   \"dotnet.projectsystem.cacheInProjectFolder\": true");
	}

	internal sealed class SliceData
	{
		public List<string> ProjectLines { get; } = [];

		public List<string> SliceDimensions { get; } = [];

		public List<string> Properties { get; } = [];

		public Dictionary<string, List<string>> ListSections { get; } = new(StringComparer.Ordinal);

		public bool IsPrimary { get; set; }
	}

	private sealed record SliceCandidate(string Path, bool IsPreferred, SliceData Slice);
}

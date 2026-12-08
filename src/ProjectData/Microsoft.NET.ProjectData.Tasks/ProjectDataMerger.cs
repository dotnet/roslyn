// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData.Tasks;

internal static class ProjectDataMerger
{
	private static readonly int CurrentMajorVersion =
		ForwardCompat.TryReadVersionHeader(CacheFormat.VersionHeader, out int major, out _) ? major : 2;

	private static readonly (string Name, bool Grouped)[] ListSections =
	[
		("commandLineArguments", false),
		("sourceFiles", true),
		("frameworkPacks", false),
		("frameworkAnalyzerReferences", false),
		("metadataReferences", true),
		("sdkAnalyzerPacks", false),
		("analyzerReferences", true),
		("sdkAnalyzerConfigPolicy", false),
		("analyzerConfigFiles", true),
		("additionalFiles", true),
		("embeddedResources", true),
		("projectReferences", true),
		("capabilities", false),
	];

	public static int Merge(string outputPath, string sliceGlob, string? targetFrameworks = null)
		=> Merge(outputPath, FindSlices(sliceGlob), [], targetFrameworks);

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
		List<string> frameworks = targetFrameworks?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];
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
			=> files.Where(static path => !string.IsNullOrWhiteSpace(path))
				.OrderBy(static path => path, StringComparers.Paths)
				.Select(Path.GetFullPath)
				.Where(seen.Add)
				.Select(path => new SliceCandidate(path, isPreferred, ParseSlice(File.ReadAllText(path))));

		static SliceCandidate SelectCurrent(IGrouping<string, SliceCandidate> candidates)
		{
			SliceCandidate[] choices = candidates.ToArray();
			return choices.FirstOrDefault(static candidate => candidate.IsPreferred)
				?? (choices.Length == 1 ? choices[0]
				: throw new InvalidOperationException(
					$"Multiple fallback ProjectData slices matched '{candidates.Key}': {string.Join("; ", choices.Select(static candidate => candidate.Path))}"));
		}
	}

	private static void AddPreservedExistingSlices(string outputPath, List<SliceData> slices)
	{
		if (!File.Exists(outputPath))
			return;
		string content = File.ReadAllText(outputPath);
		if (!ForwardCompat.TryReadVersionHeader(content, out int major, out _) || major != CurrentMajorVersion)
			return;

		// A non-Windows build preserves slices it could not evaluate, but never carries them across major formats.
		var identities = new HashSet<string>(slices.Select(GetSliceIdentity).OfType<string>(), StringComparer.OrdinalIgnoreCase);
		slices.AddRange(ParseMergedContent(content).Where(slice =>
			GetSliceIdentity(slice) is { } identity && identities.Add(identity)));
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
		directory = string.IsNullOrEmpty(directory) ? "." : directory;
		pattern = string.IsNullOrEmpty(pattern) ? "*" : pattern;
		return Directory.Exists(directory)
			? [.. Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories).OrderBy(static path => path, StringComparer.OrdinalIgnoreCase)]
			: [];
	}

	internal static void WriteMergedContent(TextWriter writer, List<SliceData> slices, string? targetFrameworks = null)
	{
		WriteBanner(writer);
		StampPrimarySlice(slices, targetFrameworks);
		List<string> sharedProject = Intersect(slices.Select(static slice => slice[CacheFormat.Sections.Project]));
		List<string> sharedProperties = Intersect(slices.Select(static slice => slice[CacheFormat.Sections.Properties]));
		Dictionary<string, List<string>> sharedSections = ListSections.ToDictionary(static section => section.Name, section => IntersectSection(slices, section),
			StringComparer.Ordinal);
		bool hasFrameworkAnalyzerReferences = slices.Any(static slice =>
			slice.Sections.ContainsKey(CacheFormat.Sections.FrameworkAnalyzerReferences));
		if (hasFrameworkAnalyzerReferences)
		{
			bool hoistFrameworkSections =
				AllSlicesHaveSameSection(slices, CacheFormat.Sections.FrameworkPacks)
				&& AllSlicesHaveSameSection(slices, CacheFormat.Sections.FrameworkAnalyzerReferences);

			// The analyzer allow-list is a fingerprint of its framework packs, so hoist both or neither.
			SetSharedFrameworkSection(CacheFormat.Sections.FrameworkPacks);
			SetSharedFrameworkSection(CacheFormat.Sections.FrameworkAnalyzerReferences);

			void SetSharedFrameworkSection(string section)
				=> sharedSections[section] = hoistFrameworkSections
					? slices[0][section]
					: [];
		}

		writer.WriteLine();
		WriteProjectSection(writer, sharedProject);
		WriteSection(writer, CacheFormat.Sections.Properties, sharedProperties);
		foreach ((string Name, bool Grouped) section in ListSections)
			WriteSection(writer, section.Name, sharedSections[section.Name]);
		// The reader falls back to the first slice, so single-slice output does not need a primary marker.
		if (slices.Count == 1)
			return;

		var sharedProjectSet = new HashSet<string>(sharedProject, StringComparer.Ordinal);
		var sharedPropertySet = new HashSet<string>(sharedProperties, StringComparer.Ordinal);
		foreach (SliceData slice in slices)
		{
			writer.WriteLine();
			writer.WriteLine(CacheFormat.SliceSeparator);
			writer.WriteLine();
			WriteProjectSection(writer, slice[CacheFormat.Sections.Project].Where(line => !sharedProjectSet.Contains(line)), slice.IsPrimary);
			WriteSection(writer, CacheFormat.Sections.SliceDimensions, slice[CacheFormat.Sections.SliceDimensions]);
			WriteSection(writer, CacheFormat.Sections.Properties, slice[CacheFormat.Sections.Properties].Where(line => !sharedPropertySet.Contains(line)));
			foreach ((string Name, bool Grouped) section in ListSections)
				WriteSection(writer, section.Name, ExceptShared(section, slice[section.Name], sharedSections[section.Name]));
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

	private static List<string> IntersectSection(List<SliceData> slices, (string Name, bool Grouped) section)
	{
		IEnumerable<List<string>> lists = slices.Select(slice => slice[section.Name]);
		if (!section.Grouped)
			return Intersect(lists);
		return Intersect(lists.Select(GroupByIndentation), static group => string.Join("\n", group))
			.SelectMany(static group => group)
			.ToList();
	}

	private static IEnumerable<string> ExceptShared((string Name, bool Grouped) section, List<string> lines, List<string> shared)
	{
		if (!section.Grouped)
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
			List<string>? first = slices[0].Sections.GetValueOrDefault(section);
			List<string>? current = slice.Sections.GetValueOrDefault(section);
			return first is null ? current is null : current is not null && first.SequenceEqual(current);
		});

	private static void StampPrimarySlice(List<SliceData> slices, string? targetFrameworks)
	{
		slices.ForEach(static slice => slice.IsPrimary = false);
		List<string> frameworks = targetFrameworks?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList() ?? [];
		SliceData? primary = frameworks
			.OrderBy(IsNetFrameworkTargetFramework)
			.Select(framework => slices.FirstOrDefault(slice => string.Equals(GetValue(slice[CacheFormat.Sections.SliceDimensions], ProjectProperties.TargetFramework),
				framework,
				StringComparison.OrdinalIgnoreCase)))
			.FirstOrDefault(static slice => slice is not null)
			?? slices.FirstOrDefault(slice => !IsNetFrameworkTargetFramework(GetValue(slice[CacheFormat.Sections.SliceDimensions], ProjectProperties.TargetFramework)));
		(primary ?? slices[0]).IsPrimary = true;
	}

	private static bool IsNetFrameworkTargetFramework(string? targetFramework)
		=> targetFramework?.Trim() is { Length: 5 or 6 } normalized
			&& normalized.StartsWith("net", StringComparison.OrdinalIgnoreCase)
			&& normalized[3] is >= '1' and <= '4'
			&& normalized[3..].All(static character => char.IsAsciiDigit(character));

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
				currentLines = data.GetOrAdd(currentSection);
				continue;
			}

			if (currentSection == CacheFormat.Sections.Project && line == CacheFormat.PrimaryMarker)
			{
				data.IsPrimary = true;
				continue;
			}

			if (currentSection != CacheFormat.Sections.Project
				|| !line.StartsWith(CacheFormat.LanguagePrefix, StringComparison.Ordinal))
			{
				currentLines?.Add(currentSection == CacheFormat.Sections.SdkAnalyzerConfigPolicy
					? ProjectDataWriter.CanonicalizeSdkAnalyzerConfigPolicyLine(line, GetValue(data[CacheFormat.Sections.Properties], ProjectProperties.TargetFrameworkIdentifier),
						GetValue(data[CacheFormat.Sections.Properties], ProjectProperties.TargetFrameworkVersion))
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
		SliceData shared = ParseSlice(segments[0]);
		if (segments.Count == 1)
			return shared[CacheFormat.Sections.SliceDimensions].Count == 0 ? [] : [shared];
		return segments.Skip(1)
			.Select(ParseSlice)
			.Where(static slice => slice[CacheFormat.Sections.SliceDimensions].Count > 0)
			.Select(slice => CombineSlices(shared, slice))
			.ToList();
	}

	private static SliceData CombineSlices(SliceData shared, SliceData diff)
	{
		diff.GetOrAdd(CacheFormat.Sections.Project).InsertRange(0, shared[CacheFormat.Sections.Project]);
		diff.GetOrAdd(CacheFormat.Sections.Properties).InsertRange(0, shared[CacheFormat.Sections.Properties]);
		foreach ((string Name, bool Grouped) section in ListSections)
		{
			if (shared.Sections.GetValueOrDefault(section.Name) is not { Count: > 0 } sharedLines)
				continue;
			if (diff.Sections.TryGetValue(section.Name, out List<string>? diffLines))
				diffLines.InsertRange(0, sharedLines);
			else
				diff.Sections[section.Name] = [.. sharedLines];
		}

		return diff;
	}

	private static string? GetSliceIdentity(SliceData slice)
		=> slice[CacheFormat.Sections.SliceDimensions].Count == 0
			? null
			: string.Join("\n", slice[CacheFormat.Sections.SliceDimensions].OrderBy(static line => line, StringComparer.OrdinalIgnoreCase));

	private static string? GetTargetFramework(SliceData slice)
		=> GetValue(slice[CacheFormat.Sections.SliceDimensions], ProjectProperties.TargetFramework)
			?? GetValue(slice[CacheFormat.Sections.Properties], ProjectProperties.TargetFramework);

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
		public Dictionary<string, List<string>> Sections { get; } = new(StringComparer.Ordinal);

		public bool IsPrimary { get; set; }

		public List<string> this[string section]
			=> this.Sections.GetValueOrDefault(section) ?? [];

		public List<string> GetOrAdd(string section)
		{
			if (!this.Sections.TryGetValue(section, out List<string>? lines))
				this.Sections.Add(section, lines = []);
			return lines;
		}
	}

	private sealed record SliceCandidate(string Path, bool IsPreferred, SliceData Slice);
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

internal static class ForwardCompat
{
	private const string VersionPrefix = "version=";
	private const string SharedSegment = "\0shared";
	private static readonly HashSet<string> KnownSections = new(CacheFormat.Sections.All, StringComparer.Ordinal);
	internal static readonly Dictionary<string, HashSet<string>> KnownMetadataBySection =
		CacheFormat.Sections.MetadataBySection.ToDictionary(
			static pair => pair.Key,
			static pair => new HashSet<string>(pair.Value, StringComparer.OrdinalIgnoreCase),
			StringComparer.Ordinal);
	internal static readonly HashSet<string> KnownPropertyKeys =
		new(ProjectProperties.All, StringComparer.OrdinalIgnoreCase);

	internal static string PreserveUnknownData(string existingText, string candidateText, int currentMajor)
	{
		if (!TryReadVersionHeader(existingText, out int existingMajor, out int existingMinor)
			|| existingMajor != currentMajor)
		{
			return candidateText;
		}

		int candidateMinor = TryReadVersionHeader(candidateText, out int candidateMajor, out int parsedMinor)
			&& candidateMajor == currentMajor ? parsedMinor : 0;
		if (existingMinor <= candidateMinor)
			return candidateText;
		List<Segment> existingSegments = ParseSegments(existingText);
		List<string> candidateLines = [.. candidateText.Split('\n')];
		List<Segment> candidateSegments = ParseSegments([.. candidateLines]);
		if (existingSegments.Count == 0 || candidateSegments.Count == 0)
			return candidateText;
		Dictionary<string, Segment> existingByIdentity =
			existingSegments.ToDictionary(static segment => segment.Identity, StringComparer.Ordinal);
		Dictionary<int, List<string>> insertions = [];
		Dictionary<int, List<string>> appends = [];
		bool changed = false;
		foreach (Segment candidate in candidateSegments)
		{
			if (existingByIdentity.TryGetValue(candidate.Identity, out Segment? existing))
			{
				changed |= PreserveUnknownSections(existing, candidate, appends);
				changed |= PreserveUnknownProperties(existing, candidate, candidateLines, insertions);
				changed |= PreserveUnknownMetadata(existing, candidate, insertions);
			}
		}

		Segment primary = candidateSegments[0];
		if (primary.VersionLineIndex >= 0)
		{
			Segment existingPrimary = existingSegments[0];
			candidateLines[primary.VersionLineIndex] =
				existingPrimary.VersionLine ?? $"{VersionPrefix}{existingMajor}.{existingMinor}";
			changed = true;
		}

		return changed ? Reassemble(candidateLines, insertions, appends) : candidateText;
	}

	internal static bool TryReadVersionHeader(string text, out int major, out int minor)
	{
		foreach (ReadOnlySpan<char> line in text.AsSpan().EnumerateLines())
		{
			if (line.IsEmpty)
				continue;
			if (line.StartsWith(VersionPrefix, StringComparison.Ordinal))
				return TryParseVersion(line, out major, out minor);
			if (line.StartsWith("hash=", StringComparison.Ordinal) || line[0] == CacheFormat.CommentChar)
				continue;
			break;
		}

		major = -1;
		minor = 0;
		return false;
	}

	internal static bool MatchesExceptForOlderMinorVersion(string existing, string candidate, int currentMajor)
	{
		if (!TryReadVersionHeader(existing, out int existingMajor, out int existingMinor)
			|| !TryReadVersionHeader(candidate, out int candidateMajor, out int candidateMinor)
			|| existingMajor != currentMajor
			|| candidateMajor != currentMajor
			|| existingMinor >= candidateMinor)
		{
			return false;
		}

		int existingStart = existing.IndexOf(VersionPrefix, StringComparison.Ordinal);
		int candidateStart = candidate.IndexOf(VersionPrefix, StringComparison.Ordinal);
		int existingEnd = existing.IndexOf('\n', existingStart);
		int candidateEnd = candidate.IndexOf('\n', candidateStart);
		existingEnd = existingEnd < 0 ? existing.Length : existingEnd;
		candidateEnd = candidateEnd < 0 ? candidate.Length : candidateEnd;
		return existing.AsSpan(0, existingStart).SequenceEqual(candidate.AsSpan(0, candidateStart))
			&& existing.AsSpan(existingEnd).SequenceEqual(candidate.AsSpan(candidateEnd));
	}

	internal static bool TryParseVersion(string versionLine, out int major, out int minor)
		=> TryParseVersion(versionLine.AsSpan(), out major, out minor);

	private static bool TryParseVersion(ReadOnlySpan<char> versionLine, out int major, out int minor)
	{
		major = -1;
		minor = 0;
		if (!versionLine.StartsWith(VersionPrefix, StringComparison.Ordinal))
			return false;

		ReadOnlySpan<char> value = versionLine[VersionPrefix.Length..];
		int dot = value.IndexOf('.');
		ReadOnlySpan<char> majorPart = dot < 0 ? value : value[..dot];
		ReadOnlySpan<char> minorPart = dot < 0 ? "0" : value[(dot + 1)..];
		if (!int.TryParse(majorPart, out major) || major <= 0)
		{
			major = -1;
			return false;
		}

		if (!int.TryParse(minorPart, out minor) || minor < 0)
			minor = int.MaxValue;
		return true;
	}

	private static bool PreserveUnknownSections(
		Segment existing,
		Segment candidate,
		Dictionary<int, List<string>> appends)
	{
		Dictionary<string, Section> candidateSections = candidate.Sections
			.Where(static section => section.Name is not null)
			.GroupBy(static section => section.Name!, StringComparer.Ordinal)
			.ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
		List<string>? pending = null;
		bool changed = false;
		foreach (Section section in existing.Sections)
		{
			if (section.Name is null)
				continue;
			if (!KnownSections.Contains(section.Name))
			{
				if (!candidateSections.ContainsKey(section.Name))
				{
					pending ??= [];
					pending.Add("");
					pending.Add(CacheFormat.SectionHeader(section.Name));
					pending.AddRange(section.Lines);
					changed = true;
				}
			}
			else if (pending is not null && candidateSections.TryGetValue(section.Name, out Section? next))
			{
				AddInsertion(appends, LineBeforeSection(candidate, next), pending);
				pending = null;
			}
		}

		if (pending is not null)
			AddInsertion(appends, candidate.LastContentLineIndex, pending);
		return changed;
	}

	private static int LineBeforeSection(Segment segment, Section section)
	{
		int anchor = section.HeaderLineIndex == segment.Start && segment.Start > 0
			? segment.Start - 1
			: segment.Start;
		if (segment.VersionLineIndex >= segment.Start && segment.VersionLineIndex < section.HeaderLineIndex)
			anchor = segment.VersionLineIndex;
		foreach (Section previous in segment.Sections)
		{
			if (previous.HeaderLineIndex >= section.HeaderLineIndex)
				break;
			anchor = Math.Max(anchor, previous.HeaderLineIndex);
			if (previous.LastLineIndex < section.HeaderLineIndex)
				anchor = Math.Max(anchor, previous.LastLineIndex);
		}

		return anchor;
	}

	private static bool PreserveUnknownProperties(
		Segment existing,
		Segment candidate,
		List<string> candidateLines,
		Dictionary<int, List<string>> insertions)
	{
		Section? existingProperties = existing.FindSection(CacheFormat.Sections.Properties);
		if (existingProperties is null)
			return false;
		List<string> unknown = existingProperties.Lines
			.Where(static line => Key(line).Length > 0 && !KnownPropertyKeys.Contains(Key(line)))
			.ToList();
		if (unknown.Count == 0)
			return false;
		Section? candidateProperties = candidate.FindSection(CacheFormat.Sections.Properties);
		if (candidateProperties is null)
		{
			Section? anchor = candidate.FindSection(CacheFormat.Sections.SliceDimensions)
				?? candidate.FindSection(CacheFormat.Sections.Project)
				?? candidate.Sections.LastOrDefault();
			int anchorIndex = anchor is null
				? candidate.LastContentLineIndex
				: Math.Max(anchor.HeaderLineIndex, anchor.LastLineIndex);
			List<string> block = ["", CacheFormat.SectionHeader(CacheFormat.Sections.Properties)];
			block.AddRange(unknown.OrderBy(Key, StringComparer.OrdinalIgnoreCase));
			AddInsertion(insertions, anchorIndex, block);
			return true;
		}

		HashSet<string> present = new(candidateProperties.Lines.Select(Key), StringComparer.OrdinalIgnoreCase);
		bool changed = false;
		foreach (string line in unknown)
		{
			string key = Key(line);
			if (!present.Add(key))
				continue;

			int anchor = candidateProperties.HeaderLineIndex;
			for (int i = 0; i < candidateProperties.Lines.Count; i++)
			{
				if (string.Compare(Key(candidateProperties.Lines[i]), key, StringComparison.OrdinalIgnoreCase) >= 0)
					break;
				anchor = candidateProperties.ContentLineIndices[i];
			}

			AddInsertion(insertions, anchor, [line]);
			changed = true;
		}

		return changed;
	}

	private static bool PreserveUnknownMetadata(
		Segment existing,
		Segment candidate,
		Dictionary<int, List<string>> insertions)
	{
		bool changed = false;
		foreach (Section existingSection in existing.Sections)
		{
			if (existingSection.Name is null
				|| !KnownSections.Contains(existingSection.Name)
				|| existingSection.Name is CacheFormat.Sections.Project
					or CacheFormat.Sections.SliceDimensions
					or CacheFormat.Sections.Properties)
			{
				continue;
			}

			KnownMetadataBySection.TryGetValue(existingSection.Name, out HashSet<string>? known);
			Section? candidateSection = candidate.FindSection(existingSection.Name);
			if (candidateSection is null)
				continue;
			Dictionary<string, Leaf> candidateLeaves = ExpandLeaves(candidateSection)
				.ToDictionary(static leaf => leaf.Path, StringComparer.Ordinal);
			foreach (Leaf existingLeaf in ExpandLeaves(existingSection))
			{
				if (!candidateLeaves.TryGetValue(existingLeaf.Path, out Leaf? candidateLeaf))
					continue;
				HashSet<string> present = new(
					candidateLeaf.Metadata.Select(static metadata => Key(metadata.Content)),
					StringComparer.OrdinalIgnoreCase);
				List<string> lines = [];
				string indent = new(' ', candidateLeaf.Indent + 1);
				foreach (MetaLine metadata in existingLeaf.Metadata)
				{
					string key = Key(metadata.Content);
					if ((known is null || !known.Contains(key)) && present.Add(key))
						lines.Add(indent + metadata.Content);
				}

				if (lines.Count == 0)
					continue;
				int anchor = candidateLeaf.Metadata.Count == 0
					? candidateLeaf.LineIndex
					: candidateLeaf.Metadata[^1].LineIndex;
				AddInsertion(insertions, anchor, lines);
				changed = true;
			}
		}

		return changed;
	}

	private static List<Segment> ParseSegments(string text) => ParseSegments(text.Split('\n'));

	private static List<Segment> ParseSegments(string[] lines)
	{
		List<Segment> result = [];
		int start = 0;
		for (int i = 0; i <= lines.Length; i++)
		{
			if (i < lines.Length && TrimCr(lines[i]) != CacheFormat.SliceSeparator)
				continue;
			result.Add(ParseSegment(lines, start, i));
			start = i + 1;
		}

		return result;
	}

	private static Segment ParseSegment(string[] lines, int start, int end)
	{
		Segment segment = new(start);
		Section? section = null;
		List<string> dimensions = [];
		for (int i = start; i < end; i++)
		{
			string line = TrimCr(lines[i]);
			if (line.Length == 0)
				continue;
			if (line.StartsWith(VersionPrefix, StringComparison.Ordinal))
			{
				segment.VersionLine = line;
				segment.VersionLineIndex = i;
				continue;
			}

			if (line[0] == CacheFormat.CommentChar)
				continue;
			if (line is ['[', .., ']'])
			{
				section = new(line[1..^1], i);
				segment.Sections.Add(section);
				continue;
			}

			segment.LastContentLineIndex = i;
			if (section is null)
				continue;
			section.Lines.Add(line);
			section.ContentLineIndices.Add(i);
			section.LastLineIndex = i;
			if (section.Name == CacheFormat.Sections.SliceDimensions)
				dimensions.Add(line);
		}

		segment.Identity = dimensions.Count == 0
			? SharedSegment
			: string.Join('\n', dimensions.Order(StringComparer.OrdinalIgnoreCase));
		if (segment.LastContentLineIndex < start)
			segment.LastContentLineIndex = Math.Max(start, end - 1);
		return segment;
	}

	private static List<Leaf> ExpandLeaves(Section section)
	{
		List<Leaf> leaves = [];
		Stack<(int Indent, string Prefix)> prefixes = [];
		Leaf? lastLeaf = null;
		for (int i = 0; i < section.Lines.Count; i++)
		{
			string line = section.Lines[i];
			int indent = line.AsSpan().IndexOfAnyExcept(' ');
			if (indent < 0)
				indent = line.Length;
			string content = line[indent..];
			if (content.StartsWith('@'))
			{
				lastLeaf?.Metadata.Add(new(content, section.ContentLineIndices[i]));
				continue;
			}

			while (prefixes.TryPeek(out var prefix) && prefix.Indent >= indent)
				prefixes.Pop();
			string path = prefixes.TryPeek(out var parent) ? parent.Prefix : "";
			if (content.EndsWith('/'))
			{
				prefixes.Push((indent, path + content));
				lastLeaf = null;
			}
			else
			{
				lastLeaf = new(path + content, section.ContentLineIndices[i], indent);
				leaves.Add(lastLeaf);
			}
		}

		return leaves;
	}

	private static string Reassemble(
		List<string> lines,
		Dictionary<int, List<string>> insertions,
		Dictionary<int, List<string>> appends)
	{
		StringBuilder result = new();
		for (int i = 0; i < lines.Count; i++)
		{
			result.Append(lines[i]);
			Append(insertions, i);
			Append(appends, i);
			if (i < lines.Count - 1)
				result.Append('\n');
		}

		return result.ToString();
		void Append(Dictionary<int, List<string>> additions, int index)
		{
			if (!additions.TryGetValue(index, out List<string>? extra))
				return;
			foreach (string line in extra)
				result.Append('\n').Append(line);
		}
	}

	private static void AddInsertion(Dictionary<int, List<string>> insertions, int index, List<string> lines)
	{
		if (!insertions.TryGetValue(index, out List<string>? existing))
			insertions[index] = existing = [];
		existing.AddRange(lines);
	}

	private static string TrimCr(string line) => line.TrimEnd('\r');

	private static string Key(string line)
	{
		ReadOnlySpan<char> span = line.AsSpan();
		if (span.StartsWith('@'))
			span = span[1..];
		int equals = span.IndexOf('=');
		return (equals < 0 ? span : span[..equals]).ToString();
	}

	private sealed class Segment(int start)
	{
		public int Start { get; } = start;

		public string Identity { get; set; } = SharedSegment;

		public string? VersionLine { get; set; }

		public int VersionLineIndex { get; set; } = -1;

		public int LastContentLineIndex { get; set; } = -1;

		public List<Section> Sections { get; } = [];

		public Section? FindSection(string name) => this.Sections.FirstOrDefault(section => section.Name == name);
	}

	private sealed class Section(string name, int headerLineIndex)
	{
		public string Name { get; } = name;

		public int HeaderLineIndex { get; } = headerLineIndex;

		public int LastLineIndex { get; set; } = -1;

		public List<string> Lines { get; } = [];

		public List<int> ContentLineIndices { get; } = [];
	}

	private sealed class Leaf(string path, int lineIndex, int indent)
	{
		public string Path { get; } = path;

		public int LineIndex { get; } = lineIndex;

		public int Indent { get; } = indent;

		public List<MetaLine> Metadata { get; } = [];
	}

	private readonly record struct MetaLine(string Content, int LineIndex);
}

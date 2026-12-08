// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

internal static class ForwardCompat
{
	// Older writers preserve unknown data from a newer same-major cache so mixed-version teams do not churn files.
	private const string VersionPrefix = "version=";
	internal static readonly HashSet<string> KnownPropertyKeys = new(ProjectProperties.All, StringComparer.OrdinalIgnoreCase);

	internal static string PreserveUnknownData(string existingText, string candidateText, int currentMajor, bool retainOlderVersion = false)
	{
		if (!TryReadVersionHeader(existingText, out int existingMajor, out int existingMinor)
			|| existingMajor != currentMajor)
		{
			return candidateText;
		}

		int candidateMinor = TryReadVersionHeader(candidateText, out int candidateMajor, out int parsedMinor)
			&& candidateMajor == currentMajor ? parsedMinor : 0;
		if (existingMinor <= candidateMinor)
			return retainOlderVersion && existingMinor < candidateMinor && MatchesExceptVersion(existingText, candidateText)
				? existingText
				: candidateText;
		List<Segment> existingSegments = ParseSegments(existingText.Split('\n'));
		List<string> candidateLines = [.. candidateText.Split('\n')];
		List<Segment> candidateSegments = ParseSegments([.. candidateLines]);
		if (existingSegments.Count == 0 || candidateSegments.Count == 0)
			return candidateText;
		Dictionary<string, Segment> existingByIdentity = new(StringComparer.Ordinal);
		foreach (Segment segment in existingSegments)
			existingByIdentity[segment.Identity] = segment;
		Dictionary<int, List<string>> insertions = [];
		Dictionary<int, List<string>> appends = [];
		bool changed = false;
		foreach (Segment candidate in candidateSegments)
		{
			if (existingByIdentity.TryGetValue(candidate.Identity, out Segment? existing))
			{
				changed |= PreserveUnknownSections(existing, candidate, appends);
				changed |= PreserveUnknownProperties(existing, candidate, insertions);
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

		foreach (var append in appends)
			AddInsertion(insertions, append.Key, append.Value);

		return changed ? Reassemble(candidateLines, insertions) : candidateText;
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

	private static bool MatchesExceptVersion(string existing, string candidate)
	{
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
		if (majorPart.IsEmpty || majorPart.IndexOfAnyExceptInRange('0', '9') >= 0
			|| !int.TryParse(majorPart, out major) || major <= 0)
		{
			major = -1;
			return false;
		}

		if (minorPart.IsEmpty || minorPart.IndexOfAnyExceptInRange('0', '9') >= 0
			|| !int.TryParse(minorPart, out minor) || minor < 0)
			minor = int.MaxValue;
		return true;
	}

	private static bool PreserveUnknownSections(
		Segment existing,
		Segment candidate,
		Dictionary<int, List<string>> appends)
	{
		Dictionary<string, Section> candidateSections = candidate.Sections
			.GroupBy(static section => section.Name!, StringComparer.Ordinal)
			.ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
		List<string>? pending = null;
		bool changed = false;
		foreach (Section section in existing.Sections)
		{
			if (section.Name is null)
				continue;
			if (!CacheFormat.Sections.All.Contains(section.Name, StringComparer.Ordinal))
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
		int sectionIndex = segment.Sections.IndexOf(section);
		if (sectionIndex > 0)
		{
			Section previous = segment.Sections[sectionIndex - 1];
			return Math.Max(previous.HeaderLineIndex, previous.LastLineIndex);
		}

		if (segment.VersionLineIndex >= segment.Start && segment.VersionLineIndex < section.HeaderLineIndex)
			return segment.VersionLineIndex;
		return section.HeaderLineIndex == segment.Start && segment.Start > 0
			? segment.Start - 1
			: segment.Start;
	}

	private static bool PreserveUnknownProperties(
		Segment existing,
		Segment candidate,
		Dictionary<int, List<string>> insertions)
	{
		Section? existingProperties = existing.Sections.FirstOrDefault(section => section.Name == CacheFormat.Sections.Properties);
		if (existingProperties is null)
			return false;
		List<string> unknown = existingProperties.Lines
			.Where(static line => Key(line).Length > 0 && !KnownPropertyKeys.Contains(Key(line)))
			.ToList();
		if (unknown.Count == 0)
			return false;
		Section? candidateProperties = candidate.Sections.FirstOrDefault(section => section.Name == CacheFormat.Sections.Properties);
		if (candidateProperties is null)
		{
			Section? anchor = candidate.Sections.FirstOrDefault(section => section.Name == CacheFormat.Sections.SliceDimensions)
				?? candidate.Sections.FirstOrDefault(section => section.Name == CacheFormat.Sections.Project)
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
				|| !CacheFormat.Sections.All.Contains(existingSection.Name, StringComparer.Ordinal)
				|| existingSection.Name is CacheFormat.Sections.Project
					or CacheFormat.Sections.SliceDimensions
					or CacheFormat.Sections.Properties)
			{
				continue;
			}

			CacheFormat.Sections.MetadataBySection.TryGetValue(existingSection.Name, out string[]? known);
			List<Leaf> existingLeaves = ExpandLeaves(existingSection);
			if (!existingLeaves.Any(leaf => leaf.Metadata.Any(
				metadata => known is null || !known.Contains(Key(metadata.Content), StringComparer.OrdinalIgnoreCase))))
				continue;

			Section? candidateSection = candidate.Sections.FirstOrDefault(section => section.Name == existingSection.Name);
			if (candidateSection is null)
				continue;
			Dictionary<string, Leaf> candidateLeaves = new(StringComparer.Ordinal);
			foreach (Leaf leaf in ExpandLeaves(candidateSection))
				candidateLeaves[leaf.Path] = leaf;
			foreach (Leaf existingLeaf in existingLeaves)
			{
				if (!candidateLeaves.TryGetValue(existingLeaf.Path, out Leaf? candidateLeaf))
					continue;
				HashSet<string> present = new(
					candidateLeaf.Metadata.Select(static metadata => Key(metadata.Content)),
					StringComparer.OrdinalIgnoreCase);
				List<string> lines = [];
				string indent = new(' ', candidateLeaf.Indent + 1);
				foreach (var metadata in existingLeaf.Metadata)
				{
					string key = Key(metadata.Content);
					if ((known is null || !known.Contains(key, StringComparer.OrdinalIgnoreCase)) && present.Add(key))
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

	private static List<Segment> ParseSegments(string[] lines)
	{
		List<Segment> result = [];
		int start = 0;
		for (int i = 0; i <= lines.Length; i++)
		{
			if (i < lines.Length && lines[i].TrimEnd('\r') != CacheFormat.SliceSeparator)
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
			string line = lines[i].TrimEnd('\r');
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
			? "\0shared"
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
		Dictionary<int, List<string>> insertions)
	{
		List<string> result = new(lines.Count + insertions.Sum(static pair => pair.Value.Count));
		for (int i = 0; i < lines.Count; i++)
		{
			result.Add(lines[i]);
			if (insertions.TryGetValue(i, out List<string>? extra))
				result.AddRange(extra);
		}

		return string.Join('\n', result);
	}

	private static void AddInsertion(Dictionary<int, List<string>> insertions, int index, List<string> lines)
	{
		if (!insertions.TryGetValue(index, out List<string>? existing))
			insertions[index] = existing = [];
		existing.AddRange(lines);
	}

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
		public readonly int Start = start;
		public readonly List<Section> Sections = [];
		public string Identity = "\0shared";
		public string? VersionLine;
		public int VersionLineIndex = -1;
		public int LastContentLineIndex = -1;

	}

	private sealed class Section(string name, int headerLineIndex)
	{
		public readonly string Name = name;
		public readonly int HeaderLineIndex = headerLineIndex;
		public readonly List<string> Lines = [];
		public readonly List<int> ContentLineIndices = [];
		public int LastLineIndex = -1;
	}

	private sealed class Leaf(string path, int lineIndex, int indent)
	{
		public readonly string Path = path;
		public readonly int LineIndex = lineIndex;
		public readonly int Indent = indent;
		public readonly List<(string Content, int LineIndex)> Metadata = [];
	}
}

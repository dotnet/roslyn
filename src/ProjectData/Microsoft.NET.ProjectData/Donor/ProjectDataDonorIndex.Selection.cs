// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Text.Json;

namespace Microsoft.NET.ProjectData;

public static partial class ProjectDataDonorIndex
{
	private const int GitMetadataCandidateLimit = 5;
	private static readonly ConcurrentDictionary<string, SelectionCacheValue> SelectionCache = new(PathComparer);
	private static readonly ConcurrentDictionary<string, WorkspaceCacheValue> WorkspaceMetadataCache = new(PathComparer);

	internal static int SelectionCacheCount => SelectionCache.Count;

	internal static int WorkspaceMetadataCacheCount => WorkspaceMetadataCache.Count;

	private static ProjectDataDonorSelection GetSelection(
		string indexPath, string workspaceRoot, ProjectDataDonorOptions options, GitQueryContext context)
	{
		FileInfo indexFile = new(indexPath);
		if (!indexFile.Exists)
			return ProjectDataDonorSelection.Empty;
		string key = $"{Path.GetFullPath(indexPath)}|{Path.GetFullPath(workspaceRoot)}|{options.GitDistanceTopK}";
		string fingerprint = $"{indexFile.LastWriteTimeUtc.Ticks}|{indexFile.Length}|{GetRecipientMetadataFingerprint(workspaceRoot, context)}";
		if (SelectionCache.TryGetValue(key, out SelectionCacheValue? cached) && cached.Fingerprint == fingerprint)
			return cached.Selection;
		ProjectDataDonorIndexFile index;
		try
		{
			index = ReadIndex(indexPath);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
		{
			if (context.WasCancelled)
				return ProjectDataDonorSelection.Empty;
			options.TraceWarning("[donor] Failed to read donor index {0}: {1}", indexPath, ex.Message);
			return ProjectDataDonorSelection.Empty;
		}

		if (index.Version != CurrentVersion)
			return ProjectDataDonorSelection.Empty;
		List<ProjectDataDonorIndexEntry> candidates = index.Entries
			.Where(entry => Directory.Exists(entry.Path) && !PathsEqual(entry.Path, workspaceRoot))
			.DistinctBy(entry => NormalizePath(entry.Path), PathComparer)
			.OrderByDescending(TimestampScore)
			.ToList();
		if (candidates.Count == 0)
			return ProjectDataDonorSelection.Empty;
		ProjectDataDonorSelection selection = CreateSelection(candidates, workspaceRoot, options, context);
		if (!context.WasCancelled)
			SelectionCache[key] = new(fingerprint, selection);
		return selection;
	}

	private static ProjectDataDonorIndexEntry GetWorkspaceMetadata(string workspaceRoot, GitQueryContext context)
	{
		string key = Path.GetFullPath(workspaceRoot);
		string fingerprint = GetRecipientMetadataFingerprint(workspaceRoot, context);
		if (WorkspaceMetadataCache.TryGetValue(key, out WorkspaceCacheValue? cached) && cached.Fingerprint == fingerprint)
			return cached.Metadata;

		ProjectDataDonorIndexEntry metadata = new()
		{
			Path = key,
			Head = RunGit(context, workspaceRoot, "rev-parse", "HEAD"),
		};
		if (!context.WasInterrupted && fingerprint == GetRecipientMetadataFingerprint(workspaceRoot, context))
			WorkspaceMetadataCache[key] = new(fingerprint, metadata);
		return metadata;
	}

	private static ProjectDataDonorSelection CreateSelection(
		List<ProjectDataDonorIndexEntry> candidates, string workspaceRoot,
		ProjectDataDonorOptions options, GitQueryContext context)
	{
		ProjectDataDonorIndexEntry recipient = GetWorkspaceMetadata(workspaceRoot, context);
		List<ProjectDataDonorIndexEntry> ranked = candidates
			.Take(GitMetadataCandidateLimit)
			.Select(entry => entry with { Head = GetWorkspaceMetadata(entry.Path, context).Head })
			.ToList();
		ranked.Sort((left, right) => Compare(left, right, recipient));
		if (ranked.Count > 0 && options.GitDistanceTopK > 0 && !IsExactHead(ranked[0], recipient))
			ranked = RefineWithGitDistance(ranked, recipient, workspaceRoot, options.GitDistanceTopK, context);
		if (context.TimedOut)
		{
			options.TraceWarning(
				"[donor] Git ranking exceeded its {0} ms budget for recipient workspace {1}; caching freshness ordering for {2} candidate worktrees until the recipient HEAD or donor index changes.",
				context.TimeoutMilliseconds,
				workspaceRoot,
				candidates.Count);
			return new(candidates);
		}

		ranked.AddRange(candidates.Skip(GitMetadataCandidateLimit).Select(entry => entry with { Head = null }));
		return new(ranked);
	}

	private static List<ProjectDataDonorIndexEntry> RefineWithGitDistance(
		List<ProjectDataDonorIndexEntry> entries, ProjectDataDonorIndexEntry recipient,
		string workspaceRoot, int topK, GitQueryContext context)
	{
		List<ProjectDataDonorIndexEntry> result = entries
			.Take(topK)
			.Select(entry => (Entry: entry, Distance: GitDistance(workspaceRoot, recipient.Head, entry.Head, context)))
			.OrderBy(item => item.Distance)
			.ThenBy(item => item.Entry, Comparer<ProjectDataDonorIndexEntry>.Create((left, right) => Compare(left, right, recipient)))
			.Select(item => item.Entry)
			.ToList();
		HashSet<string> seen = new(result.Select(entry => NormalizePath(entry.Path)), PathComparer);
		result.AddRange(entries.Where(entry => seen.Add(NormalizePath(entry.Path))));
		return result;
	}

	private static int Compare(
		ProjectDataDonorIndexEntry left, ProjectDataDonorIndexEntry right, ProjectDataDonorIndexEntry recipient)
	{
		int exactHead = IsExactHead(right, recipient).CompareTo(IsExactHead(left, recipient));
		return exactHead != 0 ? exactHead : TimestampScore(right).CompareTo(TimestampScore(left));
	}

	private static bool IsExactHead(ProjectDataDonorIndexEntry entry, ProjectDataDonorIndexEntry recipient)
		=> !string.IsNullOrEmpty(entry.Head) && entry.Head == recipient.Head;

	private static long TimestampScore(ProjectDataDonorIndexEntry entry)
		=> entry.NewestMtimeMs ?? entry.UpdatedUtc?.ToUnixTimeMilliseconds() ?? 0;

	private sealed record ProjectDataDonorSelection(IReadOnlyList<ProjectDataDonorIndexEntry> RankedEntries)
	{
		internal static ProjectDataDonorSelection Empty { get; } = new([]);
	}

	private sealed record SelectionCacheValue(string Fingerprint, ProjectDataDonorSelection Selection);

	private sealed record WorkspaceCacheValue(string Fingerprint, ProjectDataDonorIndexEntry Metadata);
}

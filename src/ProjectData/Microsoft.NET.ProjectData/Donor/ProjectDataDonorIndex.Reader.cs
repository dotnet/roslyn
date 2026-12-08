// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Microsoft.NET.ProjectData;

public static partial class ProjectDataDonorIndex
{
	public static IEnumerable<ProjectDataDonorCandidate> EnumerateDonorCandidates(
		string recipientProjectFilePath, ProjectDataDonorOptions? options, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		GitQueryContext context = new(cancellationToken);
		foreach (ProjectDataDonorCandidate candidate in EnumerateDonorCandidatesCore(recipientProjectFilePath, options, context))
		{
			cancellationToken.ThrowIfCancellationRequested();
			yield return candidate;
		}

		cancellationToken.ThrowIfCancellationRequested();
	}

	internal static IEnumerable<ProjectDataDonorCandidate> EnumerateDonorCandidatesCore(
		string recipientProjectFilePath, ProjectDataDonorOptions? options, GitQueryContext context)
	{
		if (string.IsNullOrEmpty(recipientProjectFilePath))
			yield break;
		options ??= ProjectDataDonorOptions.Default;
		if (!options.Enabled ||
			!TryResolveIndexContext(
				recipientProjectFilePath,
				options.WorkspaceRoot,
				options.IndexPath,
				out string workspaceRoot,
				out string indexPath) ||
			!TryGetRelativePath(workspaceRoot, recipientProjectFilePath, out string relativeProjectPath))
			yield break;

		bool probeUserCache = true;
		foreach (ProjectDataDonorIndexEntry entry in GetSelection(indexPath, workspaceRoot, options, context))
		{
			if (PathsEqual(entry.Path, workspaceRoot))
				continue;
			string donorProject = Path.GetFullPath(Path.Combine(entry.Path, relativeProjectPath));
			string projectCache = donorProject + ".lscache";
			if (File.Exists(projectCache))
				yield return new(projectCache, entry.Path);
			if (!probeUserCache)
				continue;
			if (!UserFolderCachePath.TryCompute(donorProject, out string userCache))
			{
				options.TraceWarning(
					"[donor] User-folder cache root is unavailable; continuing with project-folder donors for recipient {0}.",
					recipientProjectFilePath);
				probeUserCache = false;
			}
			else if (File.Exists(userCache))
			{
				yield return new(userCache, entry.Path);
			}
		}
	}

	static partial void OnIndexUpdated()
		=> SelectionCache.Clear();
}

public readonly struct ProjectDataDonorCandidate
{
	public ProjectDataDonorCandidate(string filePath, string workspaceRoot)
	{
		this.FilePath = filePath;
		this.WorkspaceRoot = workspaceRoot;
	}

	public string FilePath { get; }

	public string WorkspaceRoot { get; }
}

public sealed class ProjectDataDonorOptions
{
	private readonly ConcurrentDictionary<string, byte> reportedDonorRoots = new(ProjectDataDonorIndex.PathComparer);

	public static ProjectDataDonorOptions Default { get; } = new();

	public bool Enabled { get; set; } = IsEnabledByEnvironmentValue(
		Environment.GetEnvironmentVariable("DOTNET_PROJECTDATA_DONOR_ENABLED"));

	public string? IndexPath { get; set; }

	public string? WorkspaceRoot { get; set; }

	public int GitDistanceTopK { get; set; } = 4;

	public TraceSource? DiagnosticTraceSource { get; set; }

	internal static bool IsEnabledByEnvironmentValue(string? value) => ProjectDataDonorIndex.IsEnabledByEnvironmentValue(value);

	internal void TraceDonorUsed(string workspaceRoot)
	{
		if (!this.reportedDonorRoots.TryAdd(workspaceRoot, 0))
			return;
		this.Trace(TraceEventType.Information, "[donor] Using ProjectData from {0}", workspaceRoot);
	}

	internal void TraceWarning(string format, params object?[] args)
		=> this.Trace(TraceEventType.Warning, format, args);

	private void Trace(TraceEventType eventType, string format, params object?[] args)
	{
		if (this.DiagnosticTraceSource is { } source)
			source.TraceEvent(eventType, id: 0, format, args);
		else if (eventType == TraceEventType.Warning)
			System.Diagnostics.Trace.TraceWarning(format, args);
		else
			System.Diagnostics.Trace.TraceInformation(format, args);
	}
}

public static partial class ProjectDataDonorIndex
{
	private const int GitQueryTimeoutMilliseconds = 2000;

	private static int GitDistance(string workspaceRoot, string? leftHead, string? rightHead, GitQueryContext context)
	{
		if (string.IsNullOrEmpty(leftHead) || string.IsNullOrEmpty(rightHead))
			return int.MaxValue;
		if (leftHead == rightHead)
			return 0;
		return int.TryParse(RunGit(context, workspaceRoot, "rev-list", "--count", $"{leftHead}...{rightHead}"), out int distance)
			? distance
			: int.MaxValue;
	}

	internal static string GetRecipientMetadataFingerprint(string workspaceRoot, GitQueryContext context)
	{
		if (context.WasCancelled)
			return "git-interrupted";
		try
		{
			if (!TryGetGitDirectories(workspaceRoot, out string gitDirectory, out string commonDirectory))
				return "nogit";

			string headPath = Path.Combine(gitDirectory, "HEAD");
			string head = File.Exists(headPath) ? File.ReadAllText(headPath).Trim() : string.Empty;
			string relativeRef = head.StartsWith("ref:", StringComparison.Ordinal)
				? head[4..].Trim().Replace('/', Path.DirectorySeparatorChar)
				: string.Empty;
			string worktreeRef = Path.Combine(gitDirectory, relativeRef);
			string refPath = File.Exists(worktreeRef) ? worktreeRef : Path.Combine(commonDirectory, relativeRef);
			string fingerprint =
				$"{FileFingerprint(headPath)}|{head}|{FileFingerprint(refPath)}|" +
				$"{FileFingerprint(Path.Combine(commonDirectory, "packed-refs"))}|" +
				$"{FileFingerprint(Path.Combine(commonDirectory, "reftable", "tables.list"))}|" +
				FileFingerprint(Path.Combine(gitDirectory, "reftable", "tables.list"));
			return context.WasCancelled ? "git-interrupted" : fingerprint;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return context.WasCancelled
				? "git-interrupted"
				: "git-unavailable|" + File.GetLastWriteTimeUtc(Path.Combine(workspaceRoot, ".git")).Ticks;
		}
	}

	private static string FileFingerprint(string path)
	{
		try
		{
			FileInfo file = new(path);
			return file.Exists ? $"{path}:{file.LastWriteTimeUtc.Ticks}:{file.Length}" : path + ":missing";
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return path + ":missing";
		}
	}

	private static string? RunGit(GitQueryContext context, string workingDirectory, params string[] arguments)
	{
		if (!Directory.Exists(workingDirectory) || context.GetRemainingMilliseconds() == 0)
			return null;
		try
		{
			ProcessStartInfo startInfo = new("git")
			{
				WorkingDirectory = workingDirectory,
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true,
			};
			foreach (string argument in arguments)
				startInfo.ArgumentList.Add(argument);
			using Process? process = Process.Start(startInfo);
			if (process is null)
				return null;
			while (!process.WaitForExit(Math.Min(context.GetRemainingMilliseconds(), 50)))
			{
				if (context.GetRemainingMilliseconds() != 0)
					continue;
				try
				{
					process.Kill();
				}
				catch (InvalidOperationException)
				{
				}

				return null;
			}

			string output = process.StandardOutput.ReadToEnd();
			_ = process.StandardError.ReadToEnd();
			return process.ExitCode == 0 ? output.Trim() : null;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
		{
			return null;
		}
	}

	internal sealed class GitQueryContext(
		CancellationToken cancellationToken,
		int timeoutMilliseconds = GitQueryTimeoutMilliseconds)
	{
		private readonly long started = Environment.TickCount64;
		private readonly int timeout = timeoutMilliseconds >= 0
			? timeoutMilliseconds
			: throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));

		public bool WasCancelled => cancellationToken.IsCancellationRequested;

		public bool TimedOut
			=> !this.WasCancelled && Environment.TickCount64 - this.started >= this.timeout;

		public int TimeoutMilliseconds => this.timeout;

		public int GetRemainingMilliseconds()
		{
			if (this.WasCancelled)
				return 0;
			return (int)Math.Max(0, this.timeout - (Environment.TickCount64 - this.started));
		}
	}
}

public static partial class ProjectDataDonorIndex
{
	// Limit Git enrichment; remaining candidates retain freshness order.
	private const int GitMetadataCandidateLimit = 5;
	private const int MaximumCachedSelections = 64;

	// Every recipient project in a workspace shares one selection, so concurrent loads wait on a
	// single Git ranking instead of each spawning their own Git processes.
	private static readonly ConcurrentDictionary<string, (string Fingerprint, Lazy<(IReadOnlyList<ProjectDataDonorIndexEntry> Selection, bool Cancelled)> Selection)> SelectionCache = new(PathComparer);

	internal static int SelectionCacheCount => SelectionCache.Count;

	private static IReadOnlyList<ProjectDataDonorIndexEntry> GetSelection(
		string indexPath, string workspaceRoot, ProjectDataDonorOptions options, GitQueryContext context)
	{
		FileInfo indexFile = new(indexPath);
		if (!indexFile.Exists)
			return [];
		string key = $"{Path.GetFullPath(indexPath)}|{Path.GetFullPath(workspaceRoot)}|{options.GitDistanceTopK}";
		string fingerprint = $"{indexFile.LastWriteTimeUtc.Ticks}|{indexFile.Length}|{GetRecipientMetadataFingerprint(workspaceRoot, context)}";
		if (SelectionCache.TryGetValue(key, out var cached)
			&& cached.Fingerprint == fingerprint
			&& cached.Selection.IsValueCreated
			&& !cached.Selection.Value.Cancelled)
		{
			return cached.Selection.Value.Selection;
		}

		ProjectDataDonorIndexFile index;
		try
		{
			index = ReadIndex(indexPath);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
		{
			if (context.WasCancelled)
				return [];
			options.TraceWarning("[donor] Failed to read donor index {0}: {1}", indexPath, ex.Message);
			return [];
		}

		if (index.Version != CurrentVersion)
			return [];
		List<ProjectDataDonorIndexEntry> candidates = index.Entries
			.Where(entry => Directory.Exists(entry.Path) && !PathsEqual(entry.Path, workspaceRoot))
			.DistinctBy(entry => NormalizePath(entry.Path), PathComparer)
			.OrderByDescending(TimestampScore)
			.ToList();
		if (candidates.Count == 0)
			return [];
		while (true)
		{
			var created = (fingerprint, new Lazy<(IReadOnlyList<ProjectDataDonorIndexEntry>, bool)>(
				() => (CreateSelection(candidates, workspaceRoot, options, context), context.WasCancelled)));
			var entry = SelectionCache.AddOrUpdate(key, created, (_, existing) => existing.Fingerprint == fingerprint ? existing : created);
			(IReadOnlyList<ProjectDataDonorIndexEntry> selection, bool cancelled) = entry.Selection.Value;
			if (!cancelled)
			{
				TrimSelectionCache(key);
				return selection;
			}

			// Another caller's cancellation must not decide this caller's ranking or be cached.
			RemoveSelection(key, entry);
			if (context.WasCancelled || context.GetRemainingMilliseconds() == 0)
				return selection;
		}
	}

	private static void RemoveSelection(
		string key,
		(string Fingerprint, Lazy<(IReadOnlyList<ProjectDataDonorIndexEntry> Selection, bool Cancelled)> Selection) entry)
		=> SelectionCache.TryRemove(KeyValuePair.Create(key, entry));

	private static void TrimSelectionCache(string retainedKey)
	{
		foreach (string key in SelectionCache.Keys)
		{
			if (SelectionCache.Count <= MaximumCachedSelections)
				return;
			if (!PathComparer.Equals(key, retainedKey))
				SelectionCache.TryRemove(key, out _);
		}
	}

	private static ProjectDataDonorIndexEntry GetWorkspaceMetadata(string workspaceRoot, GitQueryContext context)
		=> new()
		{
			Path = Path.GetFullPath(workspaceRoot),
			Head = RunGit(context, workspaceRoot, "rev-parse", "HEAD"),
		};

	private static IReadOnlyList<ProjectDataDonorIndexEntry> CreateSelection(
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
			return candidates;
		}

		ranked.AddRange(candidates.Skip(GitMetadataCandidateLimit).Select(entry => entry with { Head = null }));
		return ranked;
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
		result.AddRange(entries.Skip(Math.Min(topK, entries.Count)));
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
		=> entry.NewestMtimeMs ??
			(entry.UpdatedUtc is DateTime updatedUtc ? new DateTimeOffset(updatedUtc).ToUnixTimeMilliseconds() : 0);
}

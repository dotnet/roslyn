// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;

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
		{
			yield break;
		}

		bool probeUserCache = true;
		foreach (ProjectDataDonorIndexEntry entry in GetSelection(indexPath, workspaceRoot, options, context).RankedEntries)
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
	private readonly HashSet<string> reportedDonorRoots = new(ProjectDataDonorIndex.PathComparer);

	public static ProjectDataDonorOptions Default { get; } = new();

	public bool Enabled { get; set; } = IsEnabledByEnvironmentValue(
		Environment.GetEnvironmentVariable("DOTNET_PROJECTDATA_DONOR_ENABLED"));

	public string? IndexPath { get; set; }

	public string? WorkspaceRoot { get; set; }

	public int GitDistanceTopK { get; set; } = 4;

	public TraceSource? DiagnosticTraceSource { get; set; }

	internal static bool IsEnabledByEnvironmentValue(string? value)
		=> value != "0" && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase);

	internal void TraceDonorUsed(string workspaceRoot)
	{
		lock (this.reportedDonorRoots)
		{
			if (!this.reportedDonorRoots.Add(workspaceRoot))
				return;
		}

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

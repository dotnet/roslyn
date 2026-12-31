// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

/// <summary>
/// Thin MSBuild wrapper around <see cref="ProjectDataMerger"/>: runs once on the
/// outer multi-TFM build (after <c>DispatchToInnerBuilds</c>), collects all slice
/// files matching <see cref="SliceGlob"/>, merges them into <see cref="OutputPath"/>
/// with structural deduplication, and swallows any exception so a merge fault
/// never fails the build.
/// </summary>
[MSBuildMultiThreadableTask]
public sealed class MergeProjectDataSlicesTask : Microsoft.Build.Utilities.Task, IMultiThreadableTask
{
	/// <inheritdoc/>
	public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

	/// <summary>
	/// Absolute path of the merged cache file. When empty, the user-folder cache
	/// path is computed from <see cref="ProjectFilePath"/> via
	/// <see cref="UserFolderCachePath"/>.
	/// </summary>
	public string OutputPath { get; set; } = string.Empty;

	public string SliceGlob { get; set; } = string.Empty;

	public ITaskItem[]? SliceFiles { get; set; }

	public bool PreserveExistingSlices { get; set; }

	/// <summary>
	/// Semicolon-separated <c>TargetFrameworks</c> list from the outer build, used
	/// to select the primary slice for merged multi-TFM cache files.
	/// </summary>
	public string TargetFrameworks { get; set; } = string.Empty;

	/// <summary>
	/// Required when <see cref="OutputPath"/> is empty so the user-folder layout
	/// can be derived for this project.
	/// </summary>
	public string ProjectFilePath { get; set; } = string.Empty;

	/// <summary>
	/// Project intermediate output directory (<c>$(IntermediateOutputPath)</c>). Supplied only when
	/// writing a project-folder <c>.lscache</c> file so transient <c>.tmp</c> side-files for the
	/// atomic write are placed under <c>obj/</c> (when on the same volume) instead of next to
	/// committed source. Omitted for user-folder cache writes, which already live outside the
	/// source tree and stage <c>.tmp</c> files directly in the output directory.
	/// </summary>
	public string IntermediateOutputPath { get; set; } = string.Empty;

	/// <summary>
	/// Optional override for the repo-scoped donor index path. When empty, the task resolves
	/// <c>&lt;git-common-dir&gt;\dotnet-projectdata\lscache-donor-index.json</c> from <see cref="ProjectFilePath"/>.
	/// </summary>
	public string DonorCacheIndexPath { get; set; } = string.Empty;

	/// <summary>
	/// Optional override for the logical workspace root recorded in the donor index.
	/// </summary>
	public string DonorCacheWorkspaceRoot { get; set; } = string.Empty;

	[Output]
	public bool Succeeded { get; set; }

	[Output]
	public bool FoundSlices { get; set; }

	[Output]
	public string ResolvedOutputPath { get; set; } = string.Empty;

	// Absolute forms of the path inputs and the project's environment, resolved once in Execute.
	private string projectFilePath = string.Empty;
	private ProjectDataEnvironment environment = ProjectDataEnvironment.Process;

	public override bool Execute()
	{
		bool candidateSlicesFound = false;
		if (string.IsNullOrEmpty(this.OutputPath) && string.IsNullOrEmpty(this.ProjectFilePath))
		{
			// Misconfigured task invocation — neither input is supplied so we cannot
			// determine where to write. Fail loud (Error) rather than swallow into the
			// catch-all below, which is reserved for runtime IO/parse failures.
			this.Log.LogError(
				"MergeProjectDataSlicesTask requires either OutputPath or ProjectFilePath to be specified.");
			return false;
		}

		try
		{
			this.Succeeded = false;
			this.FoundSlices = false;
			this.projectFilePath = this.TaskEnvironment.GetFullPath(this.ProjectFilePath);
			this.environment = this.TaskEnvironment.ToProjectDataEnvironment(this.Log);
			this.ResolvedOutputPath = this.ResolveOutputPath();
			string? intermediateOutputPath = this.TaskEnvironment.TryGetFullPath(this.IntermediateOutputPath);

			int count;
			if (this.SliceFiles is { Length: > 0 })
			{
				string[] sliceFiles = this.SliceFiles
					.Select(item => item.ItemSpec)
					.Where(path => !string.IsNullOrWhiteSpace(path))
					.Select(path => this.TaskEnvironment.GetFullPath(path))
					.ToArray();
				string[] existing = sliceFiles.Where(File.Exists).ToArray();
				string[] missing = sliceFiles.Except(existing, StringComparers.Paths).ToArray();
				string[] discovered = string.IsNullOrWhiteSpace(this.SliceGlob)
					? []
					: this.FindSlices()
						.Except(existing, StringComparers.Paths)
						.ToArray();
				if (missing.Length > 0)
				{
					this.Log.LogMessage(MessageImportance.Low,
						"ProjectData: skipping missing slices for {0}: {1}",
						this.ProjectFilePath,
						string.Join(";", missing));
				}

				if (discovered.Length > 0)
				{
					this.Log.LogMessage(
						MessageImportance.Low,
						"ProjectData: discovered {0} current-configuration fallback slice(s) for {1} via {2}.",
						discovered.Length,
						this.ProjectFilePath,
						this.SliceGlob);
				}

				if (existing.Length == 0 && discovered.Length == 0)
				{
					this.Log.LogMessage(MessageImportance.Low,
						"ProjectData: no slices were produced for '{0}' (expected {1}, glob {2}); removing stale output '{3}' if present.",
						this.ProjectFilePath,
						string.Join(";", sliceFiles),
						this.SliceGlob,
						this.ResolvedOutputPath);
					this.DeleteOutputPathIfNotProjectFolder();
					return true;
				}

				candidateSlicesFound = true;
				count = ProjectDataMerger.Merge(
					this.ResolvedOutputPath,
					preferredSliceFiles: existing,
					discoveredSliceFiles: discovered,
					this.TargetFrameworks,
					this.PreserveExistingSlices,
					intermediateOutputPath);
			}
			else
			{
				string[] sliceFiles = this.FindSlices().ToArray();
				if (sliceFiles.Length == 0)
				{
					this.FoundSlices = false;
					count = 0;
				}
				else
				{
					candidateSlicesFound = true;
					count = ProjectDataMerger.Merge(this.ResolvedOutputPath, sliceFiles, this.TargetFrameworks, this.PreserveExistingSlices, intermediateOutputPath);
				}
			}

			this.FoundSlices = count > 0;
			if (count == 0)
			{
				this.Log.LogMessage(MessageImportance.Low,
					"ProjectData: no slices were produced for '{0}' (glob {1}); removing stale output '{2}' if present.",
					this.ProjectFilePath,
					this.SliceGlob,
					this.ResolvedOutputPath);
				this.DeleteOutputPathIfNotProjectFolder();
			}
			else
			{
				this.Succeeded = true;
				UnsupportedProjectDataMarker.Delete(this.projectFilePath, this.environment);
				this.RecordDonorIndexEntry();
				this.Log.LogMessage(MessageImportance.Low, "ProjectData: merged {0} slices into {1}.", count, this.ResolvedOutputPath);
			}
		}
		catch (Exception ex)
		{
			this.FoundSlices = candidateSlicesFound;
			// Cache-write failures should not break the user's build, but they must be
			// visible at default verbosity so the user knows the cache might be stale.
			// ``LogMessage(Low)`` was invisible under ``-v:minimal`` (the default for
			// ``dotnet build``) and hid real diagnostics; ``LogWarning`` matches the
			// .NET SDK convention for non-fatal task failures. Catch all exception
			// types — narrowing previously caused legitimate DTB scenarios (e.g. a
			// ``KeyNotFoundException`` from a missing slice property) to fail the
			// build instead of degrading to a stale-cache warning.
			this.Log.LogWarning(
				"ProjectData: failed to merge slices into '{0}' for '{1}': {2}",
				this.ResolvedOutputPath,
				this.ProjectFilePath,
				ex);
		}
		return true;
	}

	private string ResolveOutputPath()
	{
		if (!string.IsNullOrEmpty(this.OutputPath))
		{
			return this.TaskEnvironment.GetFullPath(this.OutputPath);
		}
		if (string.IsNullOrEmpty(this.ProjectFilePath))
		{
			throw new InvalidOperationException(
				"MergeProjectDataSlicesTask: either OutputPath or ProjectFilePath must be supplied.");
		}
		return UserFolderCachePath.Compute(this.projectFilePath, this.environment);
	}

	/// <summary>
	/// Finds slices matching <see cref="SliceGlob"/>, which may be relative to the project directory.
	/// Results are canonicalized so they compare equal to the resolved <see cref="SliceFiles"/>.
	/// </summary>
	private IEnumerable<string> FindSlices()
	{
		if (string.IsNullOrWhiteSpace(this.SliceGlob))
		{
			return [];
		}

		string sliceGlob = this.TaskEnvironment.GetAbsolutePath(this.SliceGlob);
		return ProjectDataMerger.FindSlices(sliceGlob).Select(path => this.TaskEnvironment.GetFullPath(path));
	}

	private void RecordDonorIndexEntry()
	{
		ProjectDataDonorWriteOptions options = new(this.environment)
		{
			IndexPath = this.TaskEnvironment.TryGetFullPath(this.DonorCacheIndexPath),
			WorkspaceRoot = this.TaskEnvironment.TryGetFullPath(this.DonorCacheWorkspaceRoot),
		};

		bool recorded = ProjectDataDonorIndex.TryRecordWrite(this.projectFilePath, this.ResolvedOutputPath, options, out string? message);
		if (recorded && !string.IsNullOrEmpty(message))
		{
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: {0}", message);
		}
		else if (!recorded && !string.IsNullOrEmpty(message))
		{
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: failed to update donor index for {0}: {1}", this.ProjectFilePath, message);
		}
	}

	private void DeleteOutputPathIfNotProjectFolder()
	{
		if (string.IsNullOrEmpty(this.ResolvedOutputPath) ||
			string.Equals(this.ResolvedOutputPath, this.projectFilePath + ".lscache", StringComparisons.Paths))
		{
			return;
		}

		try
		{
			File.Delete(this.TaskEnvironment.GetAbsolutePath(this.ResolvedOutputPath));
		}
		catch (DirectoryNotFoundException)
		{
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: no stale output to delete at {0}; its directory does not exist.", this.ResolvedOutputPath);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			this.Log.LogWarning("ProjectData: failed to delete stale output {0}: {1}", this.ResolvedOutputPath, ex.Message);
		}
	}
}

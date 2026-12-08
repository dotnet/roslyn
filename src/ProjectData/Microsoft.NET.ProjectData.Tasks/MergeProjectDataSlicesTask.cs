// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

public sealed class MergeProjectDataSlicesTask : Microsoft.Build.Utilities.Task
{
	public string OutputPath { get; set; } = string.Empty;

	public string SliceGlob { get; set; } = string.Empty;

	public ITaskItem[]? SliceFiles { get; set; }

	public bool PreserveExistingSlices { get; set; }

	public string TargetFrameworks { get; set; } = string.Empty;

	public string ProjectFilePath { get; set; } = string.Empty;

	public string IntermediateOutputPath { get; set; } = string.Empty;

	public string DonorCacheIndexPath { get; set; } = string.Empty;

	public string DonorCacheWorkspaceRoot { get; set; } = string.Empty;

	[Output]
	public bool Succeeded { get; set; }

	[Output]
	public bool FoundSlices { get; set; }

	[Output]
	public string ResolvedOutputPath { get; set; } = string.Empty;

	public override bool Execute()
	{
		if (string.IsNullOrEmpty(this.OutputPath) && string.IsNullOrEmpty(this.ProjectFilePath))
		{
			this.Log.LogError("MergeProjectDataSlicesTask requires either OutputPath or ProjectFilePath to be specified.");
			return false;
		}

		try
		{
			this.Succeeded = this.FoundSlices = false;
			this.ResolvedOutputPath = string.IsNullOrEmpty(this.OutputPath)
				? UserFolderCachePath.Compute(this.ProjectFilePath)
				: this.OutputPath;
			bool explicitSlices = this.SliceFiles is { Length: > 0 };
			string[] requested = explicitSlices
				? this.SliceFiles!
					.Select(static item => item.ItemSpec)
					.Where(static path => !string.IsNullOrWhiteSpace(path))
					.ToArray()
				: ProjectDataMerger.FindSlices(this.SliceGlob).ToArray();
			string[] preferred = requested.Where(File.Exists).ToArray();
			string[] missing = explicitSlices ? requested.Except(preferred, StringComparers.Paths).ToArray() : [];
			string[] discovered = explicitSlices && !string.IsNullOrWhiteSpace(this.SliceGlob)
				? ProjectDataMerger.FindSlices(this.SliceGlob).Except(preferred, StringComparers.Paths).ToArray()
				: [];
			if (missing.Length > 0)
				this.Log.LogMessage(MessageImportance.Low, "ProjectData: skipping missing slices for {0}: {1}",
					this.ProjectFilePath,
					string.Join(";", missing));
			if (discovered.Length > 0)
				this.Log.LogMessage(MessageImportance.Low, "ProjectData: discovered {0} current-configuration fallback slice(s) for {1} via {2}.",
					discovered.Length,
					this.ProjectFilePath,
					this.SliceGlob);
			if (explicitSlices && preferred.Length == 0 && discovered.Length == 0)
			{
				this.DeleteOutputPathIfNotProjectFolder();
				return true;
			}

			this.FoundSlices = preferred.Length > 0 || discovered.Length > 0;
			int count = this.FoundSlices
				? ProjectDataMerger.Merge(this.ResolvedOutputPath, preferred, discovered, this.TargetFrameworks,
					this.PreserveExistingSlices, this.IntermediateOutputPath)
				: 0;
			this.FoundSlices = count > 0;
			if (count == 0)
			{
				this.DeleteOutputPathIfNotProjectFolder();
				this.Log.LogMessage(MessageImportance.Low, "ProjectData: no slice files found matching {0}; skipping merge.",
					this.SliceGlob);
				return true;
			}

			this.Succeeded = true;
			UnsupportedProjectDataMarker.Delete(this.ProjectFilePath);
			bool recorded = ProjectDataDonorIndex.TryRecordWrite(this.ProjectFilePath, this.ResolvedOutputPath,
				new()
				{
					IndexPath = string.IsNullOrEmpty(this.DonorCacheIndexPath) ? null : this.DonorCacheIndexPath,
					WorkspaceRoot = string.IsNullOrEmpty(this.DonorCacheWorkspaceRoot) ? null : this.DonorCacheWorkspaceRoot,
				},
				out string? message);
			if (!string.IsNullOrEmpty(message))
				this.Log.LogMessage(MessageImportance.Low, recorded
						? "ProjectData: {0}"
						: "ProjectData: failed to update donor index for {0}: {1}",
					recorded ? [message] : [this.ProjectFilePath, message]);

			this.Log.LogMessage(MessageImportance.Low, "ProjectData: merged {0} slices into {1}.",
				count,
				this.ResolvedOutputPath);
		}
		catch (Exception ex)
		{
			// A stale cache is preferable to failing the user's build.
			this.Log.LogWarning("ProjectData: failed to merge slices into '{0}' for '{1}': {2}", this.ResolvedOutputPath,
				this.ProjectFilePath,
				ex);
		}

		return true;
	}

	private void DeleteOutputPathIfNotProjectFolder()
	{
		if (string.IsNullOrEmpty(this.ResolvedOutputPath)
			|| string.Equals(Path.GetFullPath(this.ResolvedOutputPath), Path.GetFullPath(this.ProjectFilePath) + ".lscache",
				StringComparisons.Paths))
			return;
		try
		{
			File.Delete(this.ResolvedOutputPath);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			this.Log.LogWarning("ProjectData: failed to delete stale output {0}: {1}", this.ResolvedOutputPath,
				ex.Message);
		}
	}
}

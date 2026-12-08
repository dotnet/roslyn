// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

public sealed class WriteProjectDataSliceTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = "";

	public string OutputPath { get; set; } = "";

	public string IntermediateOutputPath { get; set; } = "";

	public string DonorCacheIndexPath { get; set; } = "";

	public string DonorCacheWorkspaceRoot { get; set; } = "";

	public bool WriteHeader { get; set; }

	public bool IsPrimary { get; set; }

	public bool LastDtbSucceeded { get; set; }

	public bool CoreCompileForced { get; set; }

	public ITaskItem[]? SliceDimensions { get; set; }

	public ITaskItem[]? Properties { get; set; }

	public string[]? CommandLineArguments { get; set; }

	public ITaskItem[]? SourceFiles { get; set; }

	public ITaskItem[]? MetadataReferences { get; set; }

	public ITaskItem[]? AnalyzerReferences { get; set; }

	public string[]? AnalyzerConfigFiles { get; set; }

	public string[]? AdditionalFiles { get; set; }

	public ITaskItem[]? EmbeddedResources { get; set; }

	public ITaskItem[]? ProjectReferences { get; set; }

	public string[]? Capabilities { get; set; }

	public ITaskItem[]? SdkKnownAnalyzerPacks { get; set; }

	public ITaskItem[]? SdkAnalyzerConfigPolicy { get; set; }

	[Output]
	public bool Succeeded { get; set; }

	[Output]
	public string ResolvedOutputPath { get; set; } = "";

	public override bool Execute()
	{
		try
		{
			this.Succeeded = false;
			this.ResolvedOutputPath = string.IsNullOrEmpty(this.OutputPath)
				? UserFolderCachePath.Compute(this.ProjectFilePath)
				: this.OutputPath;

			if (!ProjectDataWriter.TryValidateNetFrameworkReferences(
				this.ProjectFilePath,
				this.SliceDimensions,
				this.Properties,
				this.MetadataReferences,
				out string reason))
			{
				this.HandleUnsupported(reason);
				this.Log.LogMessage(
					MessageImportance.Low,
					"ProjectData: skipped writing project-data file for {0}: {1}.",
					this.ProjectFilePath,
					reason);
				return true;
			}

			if (this.CommandLineArguments is null or { Length: 0 })
			{
				if (!this.CoreCompileForced)
				{
					this.Log.LogMessage(
						MessageImportance.Low,
						"ProjectData: leaving project-data for {0} untouched; CscCommandLineArgs was empty but CoreCompile was not forced (likely skipped as up-to-date).",
						this.ProjectFilePath);
					return true;
				}

				this.HandleUnsupported("CompilerCommandLineArgumentsEmpty");
				this.Log.LogMessage(
					MessageImportance.Low,
					"ProjectData: skipped writing project-data file for {0} because CscCommandLineArgs was empty.",
					this.ProjectFilePath);
				return true;
			}

			ProjectDataWriter.AtomicWriteStreamed(
				this.ResolvedOutputPath,
				writer => ProjectDataWriter.WriteContent(writer, this),
				this.IntermediateOutputPath);
			this.Succeeded = true;
			UnsupportedProjectDataMarker.Delete(this.ProjectFilePath);
			if (this.WriteHeader && this.IsPrimary)
				this.RecordDonorIndexEntry();
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: wrote {0}.", this.ResolvedOutputPath);
		}
		catch (Exception exception)
		{
			this.Log.LogWarning(
				"ProjectData: failed to write project-data file '{0}' for '{1}': {2}",
				this.ResolvedOutputPath,
				this.ProjectFilePath,
				exception);
		}

		return true;
	}

	private void HandleUnsupported(string reason)
	{
		if (!this.IsPrimary
			|| !PathsEqual(this.ResolvedOutputPath, Path.GetFullPath(this.ProjectFilePath) + ".lscache"))
		{
			this.DeleteFileIfExists(this.ResolvedOutputPath);
		}

		if (this.IsPrimary)
			UnsupportedProjectDataMarker.Write(this.ProjectFilePath, reason);
	}

	private void RecordDonorIndexEntry()
	{
		ProjectDataDonorWriteOptions options = new()
		{
			IndexPath = NullIfEmpty(this.DonorCacheIndexPath),
			WorkspaceRoot = NullIfEmpty(this.DonorCacheWorkspaceRoot),
		};
		bool recorded = ProjectDataDonorIndex.TryRecordWrite(
			this.ProjectFilePath,
			this.ResolvedOutputPath,
			options,
			out string? message);
		if (string.IsNullOrEmpty(message))
			return;
		this.Log.LogMessage(
			MessageImportance.Low,
			recorded
				? "ProjectData: {0}"
				: "ProjectData: failed to update donor index for {0}: {1}",
			recorded ? [message] : [this.ProjectFilePath, message]);
	}

	internal void ReportDuplicateItem(ProjectDataDuplicateItemDiagnostic diagnostic)
		=> this.Log.LogMessage(
			MessageImportance.Low,
			"ProjectData: duplicate {0} item in {1}: {2}. The duplicate entry was omitted from {3}.",
			diagnostic.Section,
			diagnostic.ProjectFilePath,
			diagnostic.ItemSpec,
			this.ResolvedOutputPath);

	private static string? NullIfEmpty(string value) => string.IsNullOrEmpty(value) ? null : value;

	private static bool PathsEqual(string left, string right)
		=> Path.GetFullPath(left).Equals(Path.GetFullPath(right), StringComparisons.Paths);

	private void DeleteFileIfExists(string path)
	{
		if (string.IsNullOrEmpty(path))
			return;
		try
		{
			File.Delete(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			this.Log.LogWarning("ProjectData: failed to delete stale output {0}: {1}", path, exception.Message);
		}
	}
}

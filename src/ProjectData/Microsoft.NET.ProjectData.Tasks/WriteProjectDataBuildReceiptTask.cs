// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

/// <summary>
/// Writes a completion receipt after the outer project-level ProjectDataBuild target completes.
/// </summary>
[MSBuildMultiThreadableTask]
public sealed class WriteProjectDataBuildReceiptTask : Microsoft.Build.Utilities.Task, IMultiThreadableTask
{
	/// <inheritdoc/>
	public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

	[Required]
	public string ReceiptDirectory { get; set; } = string.Empty;

	[Required]
	public string AttemptId { get; set; } = string.Empty;

	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			string receiptPath = ProjectDataBuildReceipt.Write(
				this.TaskEnvironment.GetFullPath(this.ReceiptDirectory),
				this.AttemptId,
				this.TaskEnvironment.GetFullPath(this.ProjectFilePath));
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: wrote completed receipt for {0}: {1}", this.ProjectFilePath, receiptPath);
			return true;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
		{
			this.Log.LogError(
				"ProjectData: failed to write completed receipt for {0} in attempt {1}: {2}",
				this.ProjectFilePath,
				this.AttemptId,
				ex.Message);
			return false;
		}
	}
}

/// <summary>
/// Computes the path-safe stable project identity used to isolate one project's staged slices.
/// </summary>
[MSBuildMultiThreadableTask]
public sealed class GetProjectDataBuildProjectIdTask : Microsoft.Build.Utilities.Task, IMultiThreadableTask
{
	/// <inheritdoc/>
	public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	[Output]
	public string ProjectId { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			// The receipt directory only contributes to the path we discard; the identity is the file name.
			string receiptPath = ProjectDataBuildReceipt.GetReceiptFilePath(this.TaskEnvironment.ProjectDirectory, this.TaskEnvironment.GetFullPath(this.ProjectFilePath));
			this.ProjectId = Path.GetFileNameWithoutExtension(receiptPath);
			return true;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
		{
			this.Log.LogError("ProjectData: failed to compute the build-attempt project identity for {0}: {1}", this.ProjectFilePath, ex.Message);
			return false;
		}
	}
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Cryptography;
using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

public sealed class GetProjectDataCachePathTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	[Output]
	public string CachePath { get; set; } = string.Empty;

	[Output]
	public string UnsupportedMarkerPath { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			this.CachePath = UserFolderCachePath.Compute(this.ProjectFilePath);
			this.UnsupportedMarkerPath = UnsupportedProjectDataMarker.GetMarkerFilePath(this.ProjectFilePath);
		}
		catch (Exception ex) when (IsRecoverable(ex))
		{
			this.Log.LogWarning("ProjectData: failed to resolve user-cache path for {0}: {1}", this.ProjectFilePath, ex.Message);
		}

		return true;
	}

	internal static bool IsRecoverable(Exception ex)
		=> ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or CryptographicException;
}

public sealed class WriteUnsupportedProjectDataMarkerTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public string Reason { get; set; } = string.Empty;

	[Output]
	public string MarkerPath { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			string cachePath = UserFolderCachePath.Compute(this.ProjectFilePath);
			if (File.Exists(cachePath))
				File.Delete(cachePath);
			this.MarkerPath = UnsupportedProjectDataMarker.Write(this.ProjectFilePath, this.Reason);
			this.Log.LogMessage(
				MessageImportance.Low,
				"ProjectData: recorded unsupported marker for {0}: {1} ({2})",
				this.ProjectFilePath,
				this.MarkerPath,
				this.Reason);
		}
		catch (Exception ex) when (IsRecoverableMarkerWriteException(ex))
		{
			this.Log.LogWarning("ProjectData: failed to write unsupported marker for {0}: {1}", this.ProjectFilePath, ex.Message);
		}

		return true;
	}

	private static bool IsRecoverableMarkerWriteException(Exception ex)
		=> GetProjectDataCachePathTask.IsRecoverable(ex);
}

public sealed class WriteProjectDataBuildReceiptTask : Microsoft.Build.Utilities.Task
{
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
			string path = ProjectDataBuildReceipt.Write(this.ReceiptDirectory, this.AttemptId, this.ProjectFilePath);
			this.Log.LogMessage(MessageImportance.Low, "ProjectData: wrote completed receipt for {0}: {1}", this.ProjectFilePath, path);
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

public sealed class GetProjectDataBuildProjectIdTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	[Output]
	public string ProjectId { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			string path = ProjectDataBuildReceipt.GetReceiptFilePath(Path.GetTempPath(), this.ProjectFilePath);
			this.ProjectId = Path.GetFileNameWithoutExtension(path);
			return true;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
		{
			this.Log.LogError("ProjectData: failed to compute the build-attempt project identity for {0}: {1}", this.ProjectFilePath, ex.Message);
			return false;
		}
	}
}

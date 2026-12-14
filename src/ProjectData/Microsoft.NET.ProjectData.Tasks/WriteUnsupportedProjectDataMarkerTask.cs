// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Cryptography;
using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

/// <summary>
/// Removes stale user-cache data and writes the marker that records a project as intentionally unsupported by ProjectData.
/// </summary>
[MSBuildMultiThreadableTask]
public sealed class WriteUnsupportedProjectDataMarkerTask : Microsoft.Build.Utilities.Task, IMultiThreadableTask
{
	/// <inheritdoc/>
	public TaskEnvironment TaskEnvironment { get; set; } = TaskEnvironment.Fallback;

	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public string Reason { get; set; } = string.Empty;

	[Output]
	public string MarkerPath { get; set; } = string.Empty;

	public override bool Execute()
	{
		try
		{
			string projectFilePath = this.TaskEnvironment.GetFullPath(this.ProjectFilePath);
			ProjectDataEnvironment environment = this.TaskEnvironment.ToProjectDataEnvironment(this.Log);
			string cachePath = this.TaskEnvironment.GetAbsolutePath(UserFolderCachePath.Compute(projectFilePath, environment));
			if (File.Exists(cachePath))
			{
				File.Delete(cachePath);
			}
			this.MarkerPath = UnsupportedProjectDataMarker.Write(projectFilePath, this.Reason, environment);
			this.Log.LogMessage(
				MessageImportance.Low,
				"ProjectData: recorded unsupported marker for {0}: {1} ({2})",
				this.ProjectFilePath,
				this.MarkerPath,
				this.Reason);
		}
		catch (Exception ex) when (IsRecoverableMarkerWriteException(ex))
		{
			this.Log.LogWarning(
				"ProjectData: failed to write unsupported marker for {0}: {1}",
				this.ProjectFilePath,
				ex.Message);
		}

		return true;
	}

	private static bool IsRecoverableMarkerWriteException(Exception ex)
		=> ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException or CryptographicException;
}

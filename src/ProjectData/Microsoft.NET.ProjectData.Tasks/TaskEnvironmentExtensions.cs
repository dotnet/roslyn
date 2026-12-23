// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Microsoft.NET.ProjectData.Tasks;

/// <summary>
/// Helpers that let tasks resolve paths and environment variables against the project being built
/// rather than the MSBuild process, as required for multithreaded (<c>-mt</c>) builds.
/// </summary>
internal static class TaskEnvironmentExtensions
{
	/// <summary>
	/// Resolves <paramref name="path"/> against the project directory and canonicalizes it.
	/// Returns empty input unchanged so optional task parameters keep their "not supplied" meaning.
	/// </summary>
	[SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "The input has already been made absolute by TaskEnvironment, so GetFullPath only canonicalizes it.")]
	public static string GetFullPath(this TaskEnvironment taskEnvironment, string? path)
		=> string.IsNullOrEmpty(path)
			? string.Empty
			: Path.GetFullPath(taskEnvironment.GetAbsolutePath(path!));

	/// <summary>
	/// Like <see cref="GetFullPath"/> for optional best-effort inputs: returns <see langword="null"/> for empty input and
	/// passes malformed paths through unchanged so the consumer can report them without failing the task.
	/// </summary>
	public static string? TryGetFullPath(this TaskEnvironment taskEnvironment, string? path)
	{
		if (string.IsNullOrEmpty(path))
		{
			return null;
		}

		try
		{
			return taskEnvironment.GetFullPath(path);
		}
		catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
		{
			return path;
		}
	}

	public static ProjectDataEnvironment ToProjectDataEnvironment(
		this TaskEnvironment taskEnvironment,
		TaskLoggingHelper log,
		Func<Environment.SpecialFolder, string>? getFolderPath = null)
		=> new(taskEnvironment.GetEnvironmentVariable, taskEnvironment.GetFullPath, message => log.LogWarning("ProjectData: {0}", message), getFolderPath);
}

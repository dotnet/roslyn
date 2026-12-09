// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Runtime.InteropServices;

namespace Microsoft.NET.ProjectData;

/// <summary>
/// Supplies the environment variables that ProjectData uses to locate well-known folders.
///
/// <para>MSBuild tasks that run in multithreaded mode share one process with other projects, so
/// they must read the environment of the project being built (<c>TaskEnvironment</c>) rather
/// than the process environment. Library callers use <see cref="Process"/>.</para>
/// </summary>
internal sealed class ProjectDataEnvironment
{
	public static ProjectDataEnvironment Process { get; } = new(Environment.GetEnvironmentVariable, GetProcessFullPath);

	private readonly Func<string, string?> getEnvironmentVariable;
	private readonly Func<string, string> getFullPath;

	public ProjectDataEnvironment(Func<string, string?> getEnvironmentVariable, Func<string, string>? getFullPath = null)
	{
		this.getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
		this.getFullPath = getFullPath ?? GetProcessFullPath;
	}

	public string? GetEnvironmentVariable(string name) => this.getEnvironmentVariable(name);

	public string GetFullPath(string path) => this.getFullPath(path);

	/// <summary>
	/// Returns the path of <paramref name="folder"/>. On Unix the runtime derives the user profile
	/// from <c>HOME</c>, so use this environment's value directly. On Windows, special folders
	/// come from the shell's known-folder store, which does not depend on environment variables.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "Only reached for folders that do not depend on environment variables.")]
	public string GetFolderPath(Environment.SpecialFolder folder)
	{
		if (folder == Environment.SpecialFolder.UserProfile && !RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			return this.GetEnvironmentVariable("HOME") ?? string.Empty;
		}

		return Environment.GetFolderPath(folder);
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "Non-task library callers retain process-relative path semantics.")]
	private static string GetProcessFullPath(string path)
		=> Path.GetFullPath(path);
}

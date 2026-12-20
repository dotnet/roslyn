// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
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
	private readonly Func<Environment.SpecialFolder, string>? getFolderPath;
	private readonly Action<string> reportWarning;
	private readonly HashSet<string> reportedWarnings = new(StringComparer.Ordinal);

	public ProjectDataEnvironment(
		Func<string, string?> getEnvironmentVariable,
		Func<string, string>? getFullPath = null,
		Action<string>? reportWarning = null,
		Func<Environment.SpecialFolder, string>? getFolderPath = null)
	{
		this.getEnvironmentVariable = getEnvironmentVariable ?? throw new ArgumentNullException(nameof(getEnvironmentVariable));
		this.getFullPath = getFullPath ?? GetProcessFullPath;
		this.reportWarning = reportWarning ?? (message => System.Diagnostics.Trace.TraceWarning("[ProjectData] {0}", message));
		this.getFolderPath = getFolderPath;
	}

	public string? GetEnvironmentVariable(string name) => this.getEnvironmentVariable(name);

	public string GetFullPath(string path) => this.getFullPath(path);

	[SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "The supplied environment resolves the path before constructing the file-system object.")]
	internal FileInfo GetFileInfo(string path)
		=> new(this.GetFullPath(path));

	[SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "The supplied environment resolves the path before constructing the file-system object.")]
	internal DirectoryInfo GetDirectoryInfo(string path)
		=> new(this.GetFullPath(path));

	/// <summary>
	/// Reports a configuration problem once per environment, so callers that resolve the same
	/// paths repeatedly do not repeat the diagnostic.
	/// </summary>
	public void ReportWarning(string message)
	{
		lock (this.reportedWarnings)
		{
			if (!this.reportedWarnings.Add(message))
			{
				return;
			}
		}

		this.reportWarning(message);
	}

	/// <summary>
	/// Returns the path of <paramref name="folder"/>. Only task callers on Unix resolve the user
	/// profile directly from task <c>HOME</c> unless a caller supplies its own lookup;
	/// process callers retain the runtime's folder lookup.
	/// </summary>
	[System.Diagnostics.CodeAnalysis.SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "Task callers only use runtime lookup for folders that do not depend on environment variables.")]
	public string GetFolderPath(Environment.SpecialFolder folder)
	{
		if (this.getFolderPath is not null)
		{
			return this.getFolderPath(folder);
		}

		if (!ReferenceEquals(this, Process) &&
			folder == Environment.SpecialFolder.UserProfile &&
			!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
		{
			return this.GetEnvironmentVariable("HOME") ?? string.Empty;
		}

		return Environment.GetFolderPath(folder);
	}

	[System.Diagnostics.CodeAnalysis.SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "Non-task library callers retain process-relative path semantics.")]
	private static string GetProcessFullPath(string path)
		=> Path.GetFullPath(path);
}

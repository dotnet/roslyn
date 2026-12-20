// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Microsoft.NET.ProjectData;

/// <summary>
/// Reads and writes the repo-scoped donor index used to bootstrap ProjectData caches across sibling worktrees.
/// </summary>
[SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "Callers resolve every path against TaskEnvironment before calling into this type, so its file-system APIs only see absolute paths.")]
public static partial class ProjectDataDonorIndex
{
	private const int CurrentVersion = 2;
	private const string IndexDirectoryName = "dotnet-projectdata";
	private const string IndexFileName = "lscache-donor-index.json";
	private static readonly TimeSpan IndexLockTimeout = TimeSpan.FromSeconds(10);
	private static readonly object WriteGate = new();
	// Keep these semantics inside the source-linked donor implementation until Tasks targets net11.0
	// and can reference Microsoft.NET.ProjectData instead of compiling its own copy.
	internal static StringComparer PathComparer { get; } =
		RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
	private static StringComparison PathComparison { get; } =
		RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

	public static bool TryRecordWrite(
		string projectFilePath,
		string cacheFilePath,
		ProjectDataDonorWriteOptions? options,
		out string? message)
		=> TryRecordWrite(projectFilePath, cacheFilePath, options, out message, options?.Environment ?? ProjectDataEnvironment.Process);

	[SuppressMessage("MSBuild.TaskAuthoring", "MSBuildTask0005", Justification = "The task resolves cacheFilePath before recording the write; index and workspace paths use the supplied environment.")]
	internal static bool TryRecordWrite(
		string projectFilePath,
		string cacheFilePath,
		ProjectDataDonorWriteOptions? options,
		out string? message,
		ProjectDataEnvironment environment)
	{
		message = null;
		if (string.IsNullOrEmpty(projectFilePath) || string.IsNullOrEmpty(cacheFilePath) || !File.Exists(cacheFilePath))
		{
			return false;
		}

		options ??= new ProjectDataDonorWriteOptions(environment);
		if (!options.Enabled)
		{
			return false;
		}

		try
		{
			if (!TryResolveIndexContext(
				projectFilePath,
				options.WorkspaceRoot,
				options.IndexPath,
				out string workspaceRoot,
				out string indexPath,
				environment))
			{
				return false;
			}

			lock (WriteGate)
			{
				using FileStream indexLock = AcquireIndexLock(indexPath, environment);
				ProjectDataDonorIndexFile index = ReadIndexForWrite(indexPath, out string? recoveryMessage, environment);
				ProjectDataDonorIndexEntry entry = CreateWrittenEntry(workspaceRoot, cacheFilePath, environment);

				index.UpsertEntry(entry, environment);
				WriteIndex(indexPath, index, environment);
				OnIndexUpdated();
				message = recoveryMessage;
			}

			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException)
		{
			message = ex.Message;
			return false;
		}
	}

	private static FileStream AcquireIndexLock(string indexPath, ProjectDataEnvironment environment)
	{
		FileInfo lockFile = environment.GetFileInfo(indexPath + ".lock");
		lockFile.Directory!.Create();
		System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
		while (true)
		{
			try
			{
				return new FileStream(lockFile.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, bufferSize: 1);
			}
			catch (IOException) when (stopwatch.Elapsed < IndexLockTimeout)
			{
				Thread.Sleep(25);
			}
			catch (IOException ex)
			{
				throw new IOException($"Timed out waiting for exclusive access to donor index '{indexPath}'.", ex);
			}
		}
	}

	internal static string? TryResolveDefaultIndexPath(string projectFilePath)
	{
		return TryFindRepositoryInfo(projectFilePath, out _, out string? gitCommonDirectory, ProjectDataEnvironment.Process)
			? Path.Combine(gitCommonDirectory, IndexDirectoryName, IndexFileName)
			: null;
	}

	private static bool TryResolveIndexContext(
		string projectFilePath,
		string? workspaceRootOverride,
		string? indexPathOverride,
		out string workspaceRoot,
		out string indexPath)
		=> TryResolveIndexContext(projectFilePath, workspaceRootOverride, indexPathOverride, out workspaceRoot, out indexPath, ProjectDataEnvironment.Process);

	private static bool TryResolveIndexContext(
		string projectFilePath,
		string? workspaceRootOverride,
		string? indexPathOverride,
		out string workspaceRoot,
		out string indexPath,
		ProjectDataEnvironment environment)
	{
		workspaceRoot = string.Empty;
		indexPath = string.Empty;

		string? candidateWorkspaceRoot = workspaceRootOverride is { Length: > 0 }
			? NormalizePath(workspaceRootOverride, environment)
			: null;
		string? candidateIndexPath = indexPathOverride is { Length: > 0 }
			? environment.GetFullPath(indexPathOverride)
			: null;

		if (candidateWorkspaceRoot is null || candidateIndexPath is null)
		{
			if (!TryFindRepositoryInfo(projectFilePath, out string? discoveredWorkspaceRoot, out string? gitCommonDirectory, environment))
			{
				return false;
			}

			candidateWorkspaceRoot ??= discoveredWorkspaceRoot;
			candidateIndexPath ??= Path.Combine(gitCommonDirectory, IndexDirectoryName, IndexFileName);
		}

		workspaceRoot = NormalizePath(candidateWorkspaceRoot, environment);
		indexPath = candidateIndexPath;
		return true;
	}

	private static bool TryGetRelativePath(string root, string fullPath, out string relativePath)
	{
		relativePath = string.Empty;
		string normalizedRoot = EnsureTrailingDirectorySeparator(Path.GetFullPath(root));
		string normalizedFullPath = Path.GetFullPath(fullPath);
		if (!normalizedFullPath.StartsWith(normalizedRoot, PathComparison))
		{
			return false;
		}

		relativePath = normalizedFullPath.Substring(normalizedRoot.Length);
		return relativePath.Length > 0 && !relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
	}

	private static string EnsureTrailingDirectorySeparator(string path)
	{
		if (path.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
			path.EndsWith(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
		{
			return path;
		}

		return path + Path.DirectorySeparatorChar;
	}

	private static bool PathsEqual(string left, string right)
		=> string.Equals(NormalizePath(left), NormalizePath(right), PathComparison);

	private static bool PathsEqual(string left, string right, ProjectDataEnvironment environment)
		=> string.Equals(NormalizePath(left, environment), NormalizePath(right, environment), PathComparison);

	private static string NormalizePath(string path)
		=> NormalizePath(path, ProjectDataEnvironment.Process);

	private static string NormalizePath(string path, ProjectDataEnvironment environment)
	{
		string fullPath = environment.GetFullPath(path);
		string root = Path.GetPathRoot(fullPath) ?? string.Empty;
		return fullPath.Length > root.Length
			? fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
			: fullPath;
	}

	private static ProjectDataDonorIndexEntry CreateWrittenEntry(
		string workspaceRoot,
		string cacheFilePath,
		ProjectDataEnvironment environment)
	{
		return new ProjectDataDonorIndexEntry
		{
			Path = NormalizePath(workspaceRoot, environment),
			NewestMtimeMs = ToUnixTimeMilliseconds(File.GetLastWriteTimeUtc(environment.GetFileInfo(cacheFilePath).FullName)),
			UpdatedUtc = DateTimeOffset.UtcNow,
		};
	}

	private static bool TryFindRepositoryInfo(string projectFilePath, out string workspaceRoot, out string gitCommonDirectory, ProjectDataEnvironment environment)
	{
		workspaceRoot = string.Empty;
		gitCommonDirectory = string.Empty;

		string? current = Path.GetDirectoryName(environment.GetFullPath(projectFilePath));
		while (!string.IsNullOrEmpty(current))
		{
			string currentDirectory = current!;
			string gitPath = Path.Combine(currentDirectory, ".git");
			if (environment.GetDirectoryInfo(gitPath).Exists)
			{
				workspaceRoot = currentDirectory;
				gitCommonDirectory = gitPath;
				return true;
			}

			if (File.Exists(environment.GetFileInfo(gitPath).FullName) && TryReadGitFile(gitPath, out string gitDirectory, environment))
			{
				workspaceRoot = currentDirectory;
				gitCommonDirectory = ResolveCommonGitDirectory(gitDirectory, environment);
				return true;
			}

			current = environment.GetDirectoryInfo(current).Parent?.FullName;
		}

		return false;
	}

	private static bool TryReadGitFile(string gitFilePath, out string gitDirectory)
		=> TryReadGitFile(gitFilePath, out gitDirectory, ProjectDataEnvironment.Process);

	private static bool TryReadGitFile(string gitFilePath, out string gitDirectory, ProjectDataEnvironment environment)
	{
		gitDirectory = string.Empty;
		try
		{
			string content = File.ReadAllText(environment.GetFileInfo(gitFilePath).FullName).Trim();
			const string Prefix = "gitdir:";
			if (!content.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
			{
				return false;
			}

			string value = content.Substring(Prefix.Length).Trim();
			gitDirectory = environment.GetFullPath(Path.Combine(Path.GetDirectoryName(gitFilePath)!, value));
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return false;
		}
	}

	private static string ResolveCommonGitDirectory(string gitDirectory)
		=> ResolveCommonGitDirectory(gitDirectory, ProjectDataEnvironment.Process);

	private static string ResolveCommonGitDirectory(string gitDirectory, ProjectDataEnvironment environment)
	{
		FileInfo commonDirFile = environment.GetFileInfo(Path.Combine(gitDirectory, "commondir"));
		try
		{
			if (File.Exists(commonDirFile.FullName))
			{
				string commonDir = File.ReadAllText(commonDirFile.FullName).Trim();
				return environment.GetFullPath(Path.Combine(gitDirectory, commonDir));
			}
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}

		return gitDirectory;
	}

	private static long ToUnixTimeMilliseconds(DateTime dateTime)
		=> new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

	static partial void OnIndexUpdated();
}

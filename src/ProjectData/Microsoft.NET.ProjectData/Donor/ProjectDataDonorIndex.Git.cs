// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Diagnostics;

namespace Microsoft.NET.ProjectData;

public static partial class ProjectDataDonorIndex
{
	private const int GitQueryTimeoutMilliseconds = 2000;

	private static int GitDistance(string workspaceRoot, string? leftHead, string? rightHead, GitQueryContext context)
	{
		if (string.IsNullOrEmpty(leftHead) || string.IsNullOrEmpty(rightHead))
			return int.MaxValue;
		if (leftHead == rightHead)
			return 0;
		return int.TryParse(RunGit(context, workspaceRoot, "rev-list", "--count", $"{leftHead}...{rightHead}"), out int distance)
			? distance
			: int.MaxValue;
	}

	internal static string GetRecipientMetadataFingerprint(string workspaceRoot, GitQueryContext context)
	{
		if (context.IsCancellationRequested)
			return "git-interrupted";
		string gitPath = Path.Combine(workspaceRoot, ".git");
		try
		{
			string? gitDirectory = Directory.Exists(gitPath) ? gitPath : null;
			if (gitDirectory is null && File.Exists(gitPath))
				TryReadGitFile(gitPath, out gitDirectory);
			if (gitDirectory is null)
				return "nogit";

			string commonDirectory = ResolveCommonGitDirectory(gitDirectory);
			string headPath = Path.Combine(gitDirectory, "HEAD");
			string head = File.Exists(headPath) ? File.ReadAllText(headPath).Trim() : string.Empty;
			List<string> parts = [FileFingerprint(headPath, context), head];
			if (head.StartsWith("ref:", StringComparison.Ordinal))
			{
				string relativePath = head[4..].Trim().Replace('/', Path.DirectorySeparatorChar);
				string worktreeRef = Path.Combine(gitDirectory, relativePath);
				parts.Add(FileFingerprint(File.Exists(worktreeRef) ? worktreeRef : Path.Combine(commonDirectory, relativePath), context));
			}

			parts.Add(FileFingerprint(Path.Combine(commonDirectory, "packed-refs"), context));
			parts.Add(FileFingerprint(Path.Combine(commonDirectory, "reftable", "tables.list"), context));
			if (!PathComparer.Equals(gitDirectory, commonDirectory))
				parts.Add(FileFingerprint(Path.Combine(gitDirectory, "reftable", "tables.list"), context));
			return context.IsCancellationRequested ? "git-interrupted" : string.Join('|', parts);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return context.IsCancellationRequested
				? "git-interrupted"
				: "git-unavailable|" + File.GetLastWriteTimeUtc(gitPath).Ticks;
		}
	}

	private static string FileFingerprint(string path, GitQueryContext context)
	{
		if (context.IsCancellationRequested)
			return path + ":interrupted";
		try
		{
			FileInfo file = new(path);
			return file.Exists ? $"{path}:{file.LastWriteTimeUtc.Ticks}:{file.Length}" : path + ":missing";
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			return path + ":missing";
		}
	}

	private static string? RunGit(GitQueryContext context, string workingDirectory, params string[] arguments)
	{
		if (!Directory.Exists(workingDirectory) || context.GetRemainingMilliseconds() == 0)
			return null;
		try
		{
			using Process process = new()
			{
				StartInfo = new()
				{
					FileName = "git",
					WorkingDirectory = workingDirectory,
					UseShellExecute = false,
					RedirectStandardOutput = true,
					RedirectStandardError = true,
					CreateNoWindow = true,
				},
			};
			foreach (string argument in arguments)
				process.StartInfo.ArgumentList.Add(argument);
			if (!process.Start())
				return null;
			if (!process.WaitForExit(context.GetRemainingMilliseconds()))
			{
				_ = context.GetRemainingMilliseconds();
				try
				{
					process.Kill();
				}
				catch (InvalidOperationException)
				{
				}

				return null;
			}

			string output = process.StandardOutput.ReadToEnd();
			_ = process.StandardError.ReadToEnd();
			return process.ExitCode == 0 ? output.Trim() : null;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
		{
			return null;
		}
	}

	internal sealed class GitQueryContext
	{
		private readonly long started = Environment.TickCount64;
		private readonly CancellationToken cancellationToken;
		private readonly int timeoutMilliseconds;
		private bool wasCancelled;
		private bool timedOut;

		public GitQueryContext(CancellationToken cancellationToken)
			: this(cancellationToken, GitQueryTimeoutMilliseconds)
		{
		}

		internal GitQueryContext(CancellationToken cancellationToken, int timeoutMilliseconds)
		{
			ArgumentOutOfRangeException.ThrowIfNegative(timeoutMilliseconds);
			this.cancellationToken = cancellationToken;
			this.timeoutMilliseconds = timeoutMilliseconds;
		}

		public bool WasCancelled => this.wasCancelled;

		public bool TimedOut => this.timedOut;

		public bool WasInterrupted => this.WasCancelled || this.TimedOut;

		public int TimeoutMilliseconds => this.timeoutMilliseconds;

		public bool IsCancellationRequested
			=> this.wasCancelled |= this.cancellationToken.IsCancellationRequested;

		public int GetRemainingMilliseconds()
		{
			if (this.IsCancellationRequested)
				return 0;
			int remaining = (int)Math.Max(0, this.timeoutMilliseconds - (Environment.TickCount64 - this.started));
			this.timedOut |= remaining == 0;
			return remaining;
		}
	}
}

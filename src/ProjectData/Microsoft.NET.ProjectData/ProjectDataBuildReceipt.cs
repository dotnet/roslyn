// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Security.Cryptography;
using System.Text;

namespace Microsoft.NET.ProjectData;

public static class ProjectDataBuildReceipt
{
	public const int SchemaVersion = 2;
	public const string AggregateCompletionFileName = "aggregate.completed";

	public static string GetReceiptFilePath(string receiptDirectory, string projectFilePath)
	{
		ProjectDataEvidenceFile.Require(receiptDirectory, nameof(receiptDirectory));
		ProjectDataEvidenceFile.Require(projectFilePath, nameof(projectFilePath));
		string path = Path.GetFullPath(projectFilePath);
		if (!OperatingSystem.IsLinux())
			path = path.ToUpperInvariant();
		string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
		return Path.Combine(receiptDirectory, hash + ".completed");
	}

	public static string GetAggregateCompletionFilePath(string receiptDirectory)
		=> Path.Combine(ProjectDataEvidenceFile.Require(receiptDirectory, nameof(receiptDirectory)), AggregateCompletionFileName);

	public static string Write(string receiptDirectory, string attemptId, string projectFilePath)
	{
		Validate(receiptDirectory, attemptId);
		string project = Path.GetFullPath(ProjectDataEvidenceFile.Require(projectFilePath, nameof(projectFilePath)));
		string path = GetReceiptFilePath(receiptDirectory, project);
		ProjectDataEvidenceFile.WriteText(
			path,
			$"version={SchemaVersion}\nattempt={attemptId}\nproject={project}\n",
			retryReceipt: true);
		return path;
	}

	public static bool TryRead(
		string receiptDirectory, string attemptId, string projectFilePath, out ProjectDataBuildReceiptData receipt)
	{
		receipt = new();
		try
		{
			Validate(receiptDirectory, attemptId);
			ProjectDataEvidenceFile.Require(projectFilePath, nameof(projectFilePath));
			string path = GetReceiptFilePath(receiptDirectory, projectFilePath);
			if (!File.Exists(path))
				return false;
			Dictionary<string, string> values = ProjectDataEvidenceFile.ReadValues(path, strict: true);
			if (values.Count != 3 ||
				!ProjectDataEvidenceFile.HasVersion(values, "version", SchemaVersion) ||
				!values.TryGetValue("attempt", out string? readAttempt) ||
				readAttempt != attemptId ||
				!values.TryGetValue("project", out string? readProject) ||
				!ProjectDataEvidenceFile.PathsEqual(readProject, projectFilePath, trimEnd: true))
				return false;

			receipt = new() { AttemptId = readAttempt, ProjectFilePath = readProject, ReceiptFilePath = path };
			return true;
		}
		catch (Exception ex) when (ProjectDataEvidenceFile.IsRecoverable(ex))
		{
			System.Diagnostics.Trace.TraceWarning(
				"[ProjectDataBuildReceipt] Failed to read completion receipt for {0}: {1}",
				projectFilePath,
				ex.Message);
			return false;
		}
	}

	public static void WriteAggregateCompletion(string receiptDirectory, string attemptId)
		=> ProjectDataEvidenceFile.WriteText(
			GetAggregateCompletionFilePath(receiptDirectory),
			$"version={SchemaVersion}\nattempt={ProjectDataEvidenceFile.Require(attemptId, nameof(attemptId))}\n",
			retryReceipt: true);

	public static bool TryReadAggregateCompletion(string receiptDirectory, string attemptId)
	{
		try
		{
			Validate(receiptDirectory, attemptId);
			string path = GetAggregateCompletionFilePath(receiptDirectory);
			if (!File.Exists(path))
				return false;
			Dictionary<string, string> values = ProjectDataEvidenceFile.ReadValues(path, strict: true);
			return values.Count == 2 &&
				ProjectDataEvidenceFile.HasVersion(values, "version", SchemaVersion) &&
				values.TryGetValue("attempt", out string? readAttempt) &&
				readAttempt == attemptId;
		}
		catch (Exception ex) when (ProjectDataEvidenceFile.IsRecoverable(ex))
		{
			System.Diagnostics.Trace.TraceWarning(
				"[ProjectDataBuildReceipt] Failed to read aggregate completion for attempt {0}: {1}",
				attemptId,
				ex.Message);
			return false;
		}
	}

	private static void Validate(string receiptDirectory, string attemptId)
	{
		ProjectDataEvidenceFile.Require(receiptDirectory, nameof(receiptDirectory));
		ProjectDataEvidenceFile.Require(attemptId, nameof(attemptId));
	}
}

public sealed class ProjectDataBuildReceiptData
{
	public string AttemptId { get; set; } = string.Empty;

	public string ProjectFilePath { get; set; } = string.Empty;

	public string ReceiptFilePath { get; set; } = string.Empty;
}

internal static class ProjectDataEvidenceFile
{
	private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

	internal static StringComparer PathComparer { get; } =
		OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

	internal static Dictionary<string, string> ReadValues(string path, bool strict, CancellationToken cancellationToken = default)
	{
		Dictionary<string, string> values = new(StringComparer.Ordinal);
		foreach (string line in File.ReadLines(path))
		{
			cancellationToken.ThrowIfCancellationRequested();
			int separator = line.IndexOf('=');
			if (separator > 0)
			{
				string key = line[..separator];
				if (strict)
					values.Add(key, line[(separator + 1)..]);
				else
					values[key] = line[(separator + 1)..];
			}
			else if (strict)
				throw new FormatException($"Evidence file '{path}' contains a malformed line.");
		}

		return values;
	}

	internal static void WriteText(
		string path,
		string content,
		bool compareExisting = true,
		bool retryReceipt = false)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllText(temporaryPath, content, Utf8NoBom);
			int attemptCount = retryReceipt ? 8 : 1;
			for (int attempt = 0; attempt < attemptCount; attempt++)
			{
				try
				{
					if (File.Exists(path))
					{
						if (compareExisting && File.ReadAllText(path, Utf8NoBom) == content)
							return;
						File.Replace(temporaryPath, path, destinationBackupFileName: null);
					}
					else
					{
						File.Move(temporaryPath, path);
					}

					return;
				}
				catch (IOException ex)
				{
					if (!retryReceipt)
						throw;
					Thread.Sleep(1);
					if (attempt == attemptCount - 1)
						throw new IOException(
							$"Failed to atomically write ProjectData build receipt '{path}' after concurrent write retries.",
							ex);
				}
			}
		}
		finally
		{
			DeleteTemporaryFile(temporaryPath);
		}
	}

	private static void DeleteTemporaryFile(string path)
	{
		try
		{
			File.Delete(path);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
		}
	}

	internal static string HashFile(string path, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		using FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
		string hash = Convert.ToHexStringLower(SHA256.HashData(stream));
		cancellationToken.ThrowIfCancellationRequested();
		return hash;
	}

	internal static string HashText(string value)
		=> Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

	internal static bool HasVersion(Dictionary<string, string> values, string name, int expected)
		=> values.TryGetValue(name, out string? text) && int.TryParse(text, out int version) && version == expected;

	internal static bool PathsEqual(string left, string right, bool trimEnd = false)
		=> PathComparer.Equals(
			trimEnd ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)) : Path.GetFullPath(left),
			trimEnd ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)) : Path.GetFullPath(right));

	internal static string NormalizePath(string path)
		=> OperatingSystem.IsLinux() ? Path.GetFullPath(path) : Path.GetFullPath(path).ToLowerInvariant();

	internal static string Require(string value, string parameterName)
		=> !string.IsNullOrWhiteSpace(value)
			? value
			: throw new ArgumentException("Value cannot be null or whitespace.", parameterName);

	internal static bool IsRecoverable(Exception ex)
		=> ex is IOException
			or UnauthorizedAccessException
			or FormatException
			or ArgumentException
			or NotSupportedException
			or InvalidOperationException
			or CryptographicException;
}

public sealed class UnsupportedProjectDataMarkerData
{
	public string ProjectFilePath { get; set; } = string.Empty;

	public string Reason { get; set; } = string.Empty;

	public string MarkerFilePath { get; set; } = string.Empty;

	public string ProjectFingerprint { get; set; } = string.Empty;

	public string InputsFingerprint { get; set; } = string.Empty;
}

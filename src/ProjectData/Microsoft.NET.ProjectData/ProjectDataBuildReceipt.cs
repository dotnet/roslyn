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
		Require(receiptDirectory, nameof(receiptDirectory));
		Require(projectFilePath, nameof(projectFilePath));
		string path = Path.GetFullPath(projectFilePath);
		if (!OperatingSystem.IsLinux())
			path = path.ToUpperInvariant();
		string hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(path)));
		return Path.Combine(receiptDirectory, hash + ".completed");
	}

	public static string GetAggregateCompletionFilePath(string receiptDirectory)
		=> Path.Combine(Require(receiptDirectory, nameof(receiptDirectory)), AggregateCompletionFileName);

	public static string Write(string receiptDirectory, string attemptId, string projectFilePath)
	{
		Validate(receiptDirectory, attemptId);
		string project = Path.GetFullPath(Require(projectFilePath, nameof(projectFilePath)));
		string path = GetReceiptFilePath(receiptDirectory, project);
		ProjectDataEvidenceFile.WriteText(path, $"version={SchemaVersion}\nattempt={attemptId}\nproject={project}\n");
		return path;
	}

	public static bool TryRead(
		string receiptDirectory, string attemptId, string projectFilePath, out ProjectDataBuildReceiptData receipt)
	{
		receipt = new();
		try
		{
			Validate(receiptDirectory, attemptId);
			Require(projectFilePath, nameof(projectFilePath));
			string path = GetReceiptFilePath(receiptDirectory, projectFilePath);
			if (!File.Exists(path))
				return false;
			Dictionary<string, string> values = ProjectDataEvidenceFile.ReadValues(path, strict: true);
			if (values.Count != 3 ||
				!HasVersion(values) ||
				!values.TryGetValue("attempt", out string? readAttempt) ||
				readAttempt != attemptId ||
				!values.TryGetValue("project", out string? readProject) ||
				!PathsEqual(readProject, projectFilePath))
			{
				return false;
			}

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
	{
		Validate(receiptDirectory, attemptId);
		ProjectDataEvidenceFile.WriteText(
			GetAggregateCompletionFilePath(receiptDirectory),
			$"version={SchemaVersion}\nattempt={attemptId}\n");
	}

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
				HasVersion(values) &&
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

	private static bool HasVersion(Dictionary<string, string> values)
		=> values.TryGetValue("version", out string? text) &&
			int.TryParse(text, out int version) &&
			version == SchemaVersion;

	private static bool PathsEqual(string left, string right)
		=> string.Equals(
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
			Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
			OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

	private static void Validate(string receiptDirectory, string attemptId)
	{
		Require(receiptDirectory, nameof(receiptDirectory));
		Require(attemptId, nameof(attemptId));
	}

	private static string Require(string value, string parameterName)
		=> !string.IsNullOrWhiteSpace(value)
			? value
			: throw new ArgumentException("Value cannot be null or whitespace.", parameterName);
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

	internal static Dictionary<string, string> ReadValues(string path, bool strict, CancellationToken cancellationToken = default)
	{
		Dictionary<string, string> values = new(StringComparer.Ordinal);
		foreach (string line in File.ReadLines(path))
		{
			cancellationToken.ThrowIfCancellationRequested();
			int separator = line.IndexOf('=');
			if (separator <= 0)
			{
				if (strict)
					throw new FormatException($"Evidence file '{path}' contains a malformed line.");
				continue;
			}

			string key = line[..separator];
			string value = line[(separator + 1)..];
			if (strict && !values.TryAdd(key, value))
				throw new FormatException($"Evidence file '{path}' contains a duplicate '{key}' field.");
			if (!strict)
				values[key] = value;
		}

		return values;
	}

	internal static void WriteText(string path, string content, bool compareExisting = true)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		if (compareExisting && File.Exists(path) && File.ReadAllText(path, Utf8NoBom) == content)
			return;
		string temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
		try
		{
			File.WriteAllText(temporaryPath, content, Utf8NoBom);
			File.Move(temporaryPath, path, overwrite: true);
		}
		finally
		{
			try
			{
				File.Delete(temporaryPath);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
			}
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

	internal static bool IsRecoverable(Exception ex)
		=> ex is IOException
			or UnauthorizedAccessException
			or FormatException
			or ArgumentException
			or NotSupportedException
			or InvalidOperationException
			or CryptographicException;
}

public static class UserFolderCachePath
{
	private const string CacheRootVariable = "DOTNET_PROJECTDATA_CACHE_DIR";

	public static string Compute(string projectFilePath)
	{
		if (string.IsNullOrEmpty(projectFilePath))
			throw new ArgumentException("Project file path must be non-empty.", nameof(projectFilePath));
		string input = OperatingSystem.IsLinux() ? projectFilePath : projectFilePath.ToLowerInvariant();
		string hash = Convert.ToHexStringLower(SHA1.HashData(Encoding.UTF8.GetBytes(input)));
		return Path.Combine(GetCacheBaseDirectory(), hash[..2], hash[2..]);
	}

	internal static bool TryCompute(string projectFilePath, out string cacheFilePath)
	{
		try
		{
			cacheFilePath = Compute(projectFilePath);
			return true;
		}
		catch (InvalidOperationException)
		{
			cacheFilePath = string.Empty;
			return false;
		}
	}

	public static string GetCacheBaseDirectory()
	{
		string? path = Environment.GetEnvironmentVariable(CacheRootVariable);
		if (!string.IsNullOrWhiteSpace(path))
			return path;
		if (OperatingSystem.IsWindows())
			path = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		else if (OperatingSystem.IsMacOS())
		{
			path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
			if (!string.IsNullOrWhiteSpace(path))
				path = Path.Combine(path, "Library", "Caches");
		}
		else
		{
			path = Environment.GetEnvironmentVariable("XDG_CACHE_HOME");
			if (string.IsNullOrWhiteSpace(path))
			{
				string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
				path = string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, ".cache");
			}
		}

		if (!string.IsNullOrWhiteSpace(path))
			return OperatingSystem.IsWindows()
				? Path.Combine(path, "Microsoft", "dotnet-projectdata")
				: Path.Combine(path, "dotnet-projectdata");
		throw new InvalidOperationException($"Unable to determine the ProjectData cache root. Set {CacheRootVariable}.");
	}

	public static string FileExtension => ".lscache";
}

public static class UnsupportedProjectDataMarker
{
	public const int SchemaVersion = 1;
	public const int RulesVersion = 2;
	private static readonly string[] AncestorInputFileNames =
		["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];

	public static string GetMarkerFilePath(string projectFilePath)
		=> UserFolderCachePath.Compute(projectFilePath) + ".unsupported";

	public static bool TryReadValid(
		string projectFilePath, CancellationToken cancellationToken, out UnsupportedProjectDataMarkerData marker)
	{
		marker = new();
		cancellationToken.ThrowIfCancellationRequested();
		try
		{
			string path = GetMarkerFilePath(projectFilePath);
			if (!File.Exists(path))
				return false;
			Dictionary<string, string> values = ProjectDataEvidenceFile.ReadValues(path, strict: false, cancellationToken);
			string projectFingerprint = ComputeProjectFingerprint(projectFilePath, cancellationToken);
			string inputsFingerprint = ComputeAncestorInputsFingerprint(projectFilePath, cancellationToken);
			if (!HasVersion(values, "version", SchemaVersion) ||
				!HasVersion(values, "rulesVersion", RulesVersion) ||
				!values.TryGetValue("project", out string? project) ||
				!PathsEqual(project, projectFilePath) ||
				values.GetValueOrDefault("projectFingerprint") != projectFingerprint ||
				values.GetValueOrDefault("inputsFingerprint") != inputsFingerprint)
			{
				return false;
			}

			marker = new()
			{
				ProjectFilePath = project,
				Reason = values.GetValueOrDefault("reason", string.Empty),
				MarkerFilePath = path,
				ProjectFingerprint = projectFingerprint,
				InputsFingerprint = inputsFingerprint,
			};
			cancellationToken.ThrowIfCancellationRequested();
			return true;
		}
		catch (Exception ex) when (IsRecoverableMarkerException(ex))
		{
			cancellationToken.ThrowIfCancellationRequested();
			System.Diagnostics.Trace.TraceWarning(
				"[lscache] Failed to read unsupported-project marker for {0}: {1}",
				projectFilePath,
				ex.Message);
			return false;
		}
	}

	public static string Write(string projectFilePath, string reason)
	{
		if (string.IsNullOrWhiteSpace(reason))
			reason = "Unsupported";
		string path = GetMarkerFilePath(projectFilePath);
		string content =
			$"version={SchemaVersion}\n" +
			$"rulesVersion={RulesVersion}\n" +
			$"project={Path.GetFullPath(projectFilePath)}\n" +
			$"projectFingerprint={ComputeProjectFingerprint(projectFilePath, CancellationToken.None)}\n" +
			$"inputsFingerprint={ComputeAncestorInputsFingerprint(projectFilePath, CancellationToken.None)}\n" +
			$"reason={reason}\n";
		try
		{
			if (File.Exists(path) && File.ReadAllText(path) == content)
				return path;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
		{
			System.Diagnostics.Trace.TraceInformation(
				"[lscache] Could not compare existing unsupported-project marker for {0}; writing it: {1}",
				projectFilePath,
				ex.Message);
		}

		ProjectDataEvidenceFile.WriteText(path, content, compareExisting: false);
		return path;
	}

	public static void Delete(string projectFilePath)
	{
		try
		{
			File.Delete(GetMarkerFilePath(projectFilePath));
		}
		catch (Exception ex) when (IsRecoverableMarkerException(ex))
		{
			System.Diagnostics.Trace.TraceWarning(
				"[lscache] Failed to delete unsupported-project marker for {0}: {1}",
				projectFilePath,
				ex.Message);
		}
	}

	public static string ComputeProjectFingerprint(string projectFilePath, CancellationToken cancellationToken)
		=> ProjectDataEvidenceFile.HashFile(Path.GetFullPath(projectFilePath), cancellationToken);

	public static string ComputeAncestorInputsFingerprint(string projectFilePath, CancellationToken cancellationToken)
	{
		List<string> inputs = [];
		for (string? directory = Path.GetDirectoryName(Path.GetFullPath(projectFilePath));
			directory is not null;
			directory = Directory.GetParent(directory)?.FullName)
		{
			cancellationToken.ThrowIfCancellationRequested();
			inputs.AddRange(AncestorInputFileNames
				.Select(name => Path.Combine(directory, name))
				.Where(File.Exists)
				.Select(Path.GetFullPath));
		}

		inputs.Sort(PathComparer);
		StringBuilder text = new();
		foreach (string input in inputs)
		{
			cancellationToken.ThrowIfCancellationRequested();
			text.AppendLine(NormalizePath(input));
			text.AppendLine(ProjectDataEvidenceFile.HashFile(input, cancellationToken));
		}

		cancellationToken.ThrowIfCancellationRequested();
		return ProjectDataEvidenceFile.HashText(text.ToString());
	}

	private static bool HasVersion(Dictionary<string, string> values, string name, int expected)
		=> values.TryGetValue(name, out string? text) && int.TryParse(text, out int version) && version == expected;

	private static bool PathsEqual(string left, string right)
		=> string.Equals(Path.GetFullPath(left), Path.GetFullPath(right),
			OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

	private static string NormalizePath(string path)
		=> OperatingSystem.IsLinux() ? Path.GetFullPath(path) : Path.GetFullPath(path).ToLowerInvariant();

	private static int PathComparer(string left, string right)
		=> string.Compare(left, right,
			OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

	private static bool IsRecoverableMarkerException(Exception ex)
		=> ProjectDataEvidenceFile.IsRecoverable(ex);
}

public sealed class UnsupportedProjectDataMarkerData
{
	public string ProjectFilePath { get; set; } = string.Empty;

	public string Reason { get; set; } = string.Empty;

	public string MarkerFilePath { get; set; } = string.Empty;

	public string ProjectFingerprint { get; set; } = string.Empty;

	public string InputsFingerprint { get; set; } = string.Empty;
}

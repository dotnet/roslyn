// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.NET.ProjectData;

public sealed class ProjectDataBuildAttemptManifest
{
	public const int SchemaVersion = 1;
	public const string FileName = "attempt.manifest.json";

	public int Version { get; set; } = SchemaVersion;

	public string AttemptId { get; set; } = string.Empty;

	public bool BuildFinished { get; set; }

	public bool BuildSucceeded { get; set; }

	public bool BuildCancelled { get; set; }

	public bool ProjectDataBuildSubmissionObserved { get; set; }

	public string CompletedUtc { get; set; } = string.Empty;

	public int TruncatedDiagnosticCount { get; set; }

	public int TruncatedSubmissionCount { get; set; }

	public int TruncatedContextCount { get; set; }

	public ProjectDataBuildSubmissionRecord[] Submissions { get; set; } = [];

	public ProjectDataBuildContextRecord[] Contexts { get; set; } = [];

	public ProjectDataBuildDiagnosticRecord[] Diagnostics { get; set; } = [];

	public static string GetManifestFilePath(string receiptDirectory)
		=> Path.Combine(Require(receiptDirectory, nameof(receiptDirectory)), FileName);

	public static bool TryRead(string receiptDirectory, string attemptId, out ProjectDataBuildAttemptManifest manifest)
	{
		manifest = new();
		try
		{
			Require(attemptId, nameof(attemptId));
			string path = GetManifestFilePath(receiptDirectory);
			if (!File.Exists(path))
				return false;

			ProjectDataBuildAttemptManifest? read = JsonSerializer.Deserialize(
				File.ReadAllText(path),
				ProjectDataBuildJsonSerializerContext.Default.ProjectDataBuildAttemptManifest);
			if (read is null ||
				read.Version != SchemaVersion ||
				!string.Equals(read.AttemptId, attemptId, StringComparison.Ordinal))
			{
				return false;
			}

			read.Submissions ??= [];
			read.Contexts ??= [];
			read.Diagnostics ??= [];
			manifest = read;
			return true;
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or ArgumentException or NotSupportedException)
		{
			System.Diagnostics.Trace.TraceWarning(
				"[ProjectDataBuildAttemptManifest] Failed to read manifest for attempt {0}: {1}",
				attemptId,
				ex.Message);
			return false;
		}
	}

	private static string Require(string value, string parameterName)
		=> !string.IsNullOrWhiteSpace(value)
			? value
			: throw new ArgumentException("Value cannot be null or whitespace.", parameterName);
}

public sealed class ProjectDataBuildSubmissionRecord
{
	public int SubmissionId { get; set; }

	public string Phase { get; set; } = string.Empty;

	public bool MSBuildIsRestoring { get; set; }

	public string[] EntryProjects { get; set; } = [];

	public string[] TargetNames { get; set; } = [];

	public ProjectDataBuildEventContextRecord? Context { get; set; }
}

public sealed class ProjectDataBuildContextRecord
{
	public string Kind { get; set; } = string.Empty;

	public string ProjectFilePath { get; set; } = string.Empty;

	public ProjectDataBuildEventContextRecord? Context { get; set; }

	public ProjectDataBuildEventContextRecord? ParentContext { get; set; }
}

public sealed class ProjectDataBuildDiagnosticRecord
{
	public const string FileProjectPathSource = "File";
	public const string ProjectFileProjectPathSource = "ProjectFile";
	public const string ContextProjectPathSource = "Context";
	public const string UnknownProjectPathSource = "Unknown";

	public string Severity { get; set; } = string.Empty;

	public string Phase { get; set; } = string.Empty;

	public string ProjectFilePath { get; set; } = string.Empty;

	public string ProjectFilePathSource { get; set; } = UnknownProjectPathSource;

	public string FilePath { get; set; } = string.Empty;

	public string Code { get; set; } = string.Empty;

	public string Message { get; set; } = string.Empty;

	public int Line { get; set; }

	public int Column { get; set; }

	public ProjectDataBuildEventContextRecord? Context { get; set; }
}

public sealed class ProjectDataBuildEventContextRecord
{
	public int NodeId { get; set; }

	public int ProjectContextId { get; set; }

	public int ProjectInstanceId { get; set; }

	public int TargetId { get; set; }

	public int TaskId { get; set; }

	public int SubmissionId { get; set; }

	public int EvaluationId { get; set; }

	public long BuildRequestId { get; set; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProjectDataBuildAttemptManifest))]
internal sealed partial class ProjectDataBuildJsonSerializerContext : JsonSerializerContext;

public static class ProjectDataBuildDiagnosticProtocol
{
	public const int Version = 1;
	public const string Prefix = "@@CSDEVKIT_PROJECTDATA_DIAGNOSTIC@@";

	public static string Encode(string attemptId, ProjectDataBuildDiagnosticRecord diagnostic)
	{
		if (string.IsNullOrWhiteSpace(attemptId))
			throw new ArgumentException("Value cannot be null or whitespace.", nameof(attemptId));
		ArgumentNullException.ThrowIfNull(diagnostic);
		return string.Join(
			"|",
			Prefix + Version.ToString(CultureInfo.InvariantCulture),
			EncodeField(attemptId),
			EncodeField(diagnostic.Phase),
			EncodeField(diagnostic.Severity),
			EncodeField(diagnostic.ProjectFilePath),
			EncodeField(diagnostic.FilePath),
			EncodeField(diagnostic.Code),
			diagnostic.Line.ToString(CultureInfo.InvariantCulture),
			diagnostic.Column.ToString(CultureInfo.InvariantCulture),
			EncodeField(diagnostic.Message));
	}

	public static bool TryDecode(string line, string expectedAttemptId, out ProjectDataBuildDiagnosticRecord diagnostic)
	{
		diagnostic = new();
		if (string.IsNullOrEmpty(line) ||
			string.IsNullOrEmpty(expectedAttemptId) ||
			!line.StartsWith(Prefix, StringComparison.Ordinal))
		{
			return false;
		}

		try
		{
			string[] fields = line.Split('|');
			if (fields.Length != 10 ||
				fields[0] != Prefix + Version.ToString(CultureInfo.InvariantCulture) ||
				DecodeField(fields[1]) != expectedAttemptId ||
				!int.TryParse(fields[7], NumberStyles.Integer, CultureInfo.InvariantCulture, out int lineNumber) ||
				!int.TryParse(fields[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out int columnNumber))
			{
				return false;
			}

			diagnostic = new()
			{
				Phase = DecodeField(fields[2]),
				Severity = DecodeField(fields[3]),
				ProjectFilePath = DecodeField(fields[4]),
				FilePath = DecodeField(fields[5]),
				Code = DecodeField(fields[6]),
				Line = lineNumber,
				Column = columnNumber,
				Message = DecodeField(fields[9]),
			};
			return true;
		}
		catch (Exception ex) when (ex is FormatException or ArgumentException)
		{
			return false;
		}
	}

	private static string EncodeField(string? value)
		=> Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? string.Empty));

	private static string DecodeField(string value)
		=> Encoding.UTF8.GetString(Convert.FromBase64String(value));
}

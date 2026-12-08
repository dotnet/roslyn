// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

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
		=> Path.Combine(ProjectDataEvidenceFile.Require(receiptDirectory, nameof(receiptDirectory)), FileName);

	public static bool TryRead(string receiptDirectory, string attemptId, out ProjectDataBuildAttemptManifest manifest)
	{
		manifest = new();
		try
		{
			ProjectDataEvidenceFile.Require(attemptId, nameof(attemptId));
			string path = GetManifestFilePath(receiptDirectory);
			if (!File.Exists(path))
				return false;

			ProjectDataBuildAttemptManifest? read = JsonSerializer.Deserialize(
				File.ReadAllText(path),
				ProjectDataBuildJsonSerializerContext.Default.ProjectDataBuildAttemptManifest);
			if (read is null ||
				read.Version != SchemaVersion ||
				!string.Equals(read.AttemptId, attemptId, StringComparison.Ordinal))
				return false;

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

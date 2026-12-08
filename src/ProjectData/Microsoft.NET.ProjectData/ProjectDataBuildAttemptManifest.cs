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

			using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
			JsonElement root = document.RootElement;
			if (root.ValueKind != JsonValueKind.Object
				|| Int(root, "version") != SchemaVersion
				|| Get(root, "attemptId", JsonValueKind.String)?.GetString() != attemptId)
			{
				return false;
			}

			// Read field by field so one malformed value defaults only that value.
			manifest = new()
			{
				AttemptId = attemptId,
				BuildFinished = Bool(root, "buildFinished"),
				BuildSucceeded = Bool(root, "buildSucceeded"),
				BuildCancelled = Bool(root, "buildCancelled"),
				ProjectDataBuildSubmissionObserved = Bool(root, "projectDataBuildSubmissionObserved"),
				CompletedUtc = Str(root, "completedUtc"),
				TruncatedDiagnosticCount = Int(root, "truncatedDiagnosticCount"),
				TruncatedSubmissionCount = Int(root, "truncatedSubmissionCount"),
				TruncatedContextCount = Int(root, "truncatedContextCount"),
				Submissions = Objects(root, "submissions", static element => new ProjectDataBuildSubmissionRecord
				{
					SubmissionId = Int(element, "submissionId"),
					Phase = Str(element, "phase"),
					MSBuildIsRestoring = Bool(element, "msBuildIsRestoring"),
					EntryProjects = Strings(element, "entryProjects"),
					TargetNames = Strings(element, "targetNames"),
					Context = Context(element, "context"),
				}),
				Contexts = Objects(root, "contexts", static element => new ProjectDataBuildContextRecord
				{
					Kind = Str(element, "kind"),
					ProjectFilePath = Str(element, "projectFilePath"),
					Context = Context(element, "context"),
					ParentContext = Context(element, "parentContext"),
				}),
				Diagnostics = Objects(root, "diagnostics", static element => new ProjectDataBuildDiagnosticRecord
				{
					Severity = Str(element, "severity"),
					Phase = Str(element, "phase"),
					ProjectFilePath = Str(element, "projectFilePath"),
					ProjectFilePathSource = Str(element, "projectFilePathSource"),
					FilePath = Str(element, "filePath"),
					Code = Str(element, "code"),
					Message = Str(element, "message"),
					Line = Int(element, "line"),
					Column = Int(element, "column"),
					Context = Context(element, "context"),
				}),
			};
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

	private static JsonElement? Get(JsonElement owner, string name, JsonValueKind kind)
		=> owner.TryGetProperty(name, out JsonElement value) && value.ValueKind == kind ? value : null;

	private static string Str(JsonElement owner, string name)
		=> Get(owner, name, JsonValueKind.String)?.GetString() ?? string.Empty;

	private static int Int(JsonElement owner, string name)
		=> Get(owner, name, JsonValueKind.Number) is { } value && value.TryGetInt32(out int result) ? result : 0;

	private static bool Bool(JsonElement owner, string name)
		=> Get(owner, name, JsonValueKind.True) is not null;

	private static string[] Strings(JsonElement owner, string name)
		=> Get(owner, name, JsonValueKind.Array) is { } array
			? [.. array.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.String).Select(static e => e.GetString() ?? string.Empty)]
			: [];

	private static T[] Objects<T>(JsonElement owner, string name, Func<JsonElement, T> read)
		=> Get(owner, name, JsonValueKind.Array) is { } array
			? [.. array.EnumerateArray().Where(static e => e.ValueKind == JsonValueKind.Object).Select(read)]
			: [];

	private static ProjectDataBuildEventContextRecord? Context(JsonElement owner, string name)
		=> Get(owner, name, JsonValueKind.Object) is { } element
			? new()
			{
				NodeId = Int(element, "nodeId"),
				ProjectContextId = Int(element, "projectContextId"),
				ProjectInstanceId = Int(element, "projectInstanceId"),
				TargetId = Int(element, "targetId"),
				TaskId = Int(element, "taskId"),
				SubmissionId = Int(element, "submissionId"),
				EvaluationId = Int(element, "evaluationId"),
				BuildRequestId = Get(element, "buildRequestId", JsonValueKind.Number) is { } id && id.TryGetInt64(out long value) ? value : 0,
			}
			: null;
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

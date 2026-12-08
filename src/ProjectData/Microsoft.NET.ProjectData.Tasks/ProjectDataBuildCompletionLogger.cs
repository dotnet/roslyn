// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Text;
using System.Text.Json;
using Microsoft.Build.Framework;
using Microsoft.NET.ProjectData;

namespace Microsoft.NET.ProjectData.Tasks;

public sealed class ProjectDataBuildCompletionLogger : ILogger
{
	private const int MaxDiagnosticsPerProject = 5;
	private const int MaxDiagnostics = 200;
	private const int MaxSubmissions = 1024;
	private const int MaxContexts = 20_000;
	private static readonly string[] ProjectExtensions = [".csproj", ".vbproj", ".fsproj", ".vcxproj", ".esproj", ".proj"];
	private readonly object gate = new();
	private readonly List<ProjectDataBuildSubmissionRecord> submissions = [];
	private readonly List<ProjectDataBuildContextRecord> contexts = [];
	private readonly List<ProjectDataBuildDiagnosticRecord> diagnostics = [];
	private readonly Dictionary<string, string> projectByContext = new(StringComparer.Ordinal);
	private readonly Dictionary<int, string> phaseBySubmission = [];
	private readonly ProjectDataBuildAttemptManifest manifest = new();
	private string receiptDirectory = string.Empty;
	private string attemptId = string.Empty;
	private string latestPhase = "Unknown";
	private bool emitWarningFrames;
	private IEventSource? eventSource;

	public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Quiet;

	public string? Parameters { get; set; }

	internal TextWriter DiagnosticWriter { get; set; } = Console.Error;

	public void Initialize(IEventSource eventSource)
		=> RunSafely(
			() =>
			{
				ArgumentNullException.ThrowIfNull(eventSource);
				if (!TryParseParameters(this.Parameters, out this.receiptDirectory, out this.attemptId, out this.emitWarningFrames))
				{
					TryWriteLoggerError("ProjectDataBuild completion logger parameters were invalid.");
					return;
				}

				this.manifest.AttemptId = this.attemptId;
				this.eventSource = eventSource;
				eventSource.AnyEventRaised += this.OnAnyEventRaised;
			},
			"ProjectDataBuild completion logger failed to initialize");

	public void Shutdown()
		=> RunSafely(
			() =>
			{
				if (this.eventSource is not null && this.manifest.BuildCancelled && !this.manifest.BuildFinished)
					this.WriteEvidence();
				if (this.eventSource is not null)
				{
					this.eventSource.AnyEventRaised -= this.OnAnyEventRaised;
					this.eventSource = null;
				}
			},
			"ProjectDataBuild completion logger failed during shutdown");

	private void OnAnyEventRaised(object sender, BuildEventArgs e)
	{
		_ = sender;
		try
		{
			lock (this.gate)
			{
				switch (e)
				{
					case BuildSubmissionStartedEventArgs submission:
						this.RecordSubmission(submission);
						break;
					case ProjectStartedEventArgs project:
						this.RecordContext("Project", project.ProjectFile, project.BuildEventContext, project.ParentProjectBuildEventContext);
						break;
					case ProjectEvaluationStartedEventArgs evaluation:
						this.RecordContext("Evaluation", evaluation.ProjectFile, evaluation.BuildEventContext, parentContext: null);
						break;
					case BuildErrorEventArgs error:
						this.RecordDiagnostic(error);
						break;
					case BuildWarningEventArgs warning:
						this.RecordDiagnostic(warning);
						break;
					case BuildCanceledEventArgs:
						this.manifest.BuildCancelled = true;
						this.manifest.CompletedUtc = DateTimeOffset.UtcNow.ToString("O");
						this.WriteEvidence();
						break;
					case BuildFinishedEventArgs finished:
						this.manifest.BuildFinished = true;
						this.manifest.BuildSucceeded = finished.Succeeded;
						this.manifest.CompletedUtc = finished.Timestamp.ToUniversalTime().ToString("O");
						this.WriteEvidence();
						break;
				}
			}
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"ProjectDataBuild completion logger ignored an event failure: {ex.Message}");
		}
	}

	private void RecordSubmission(BuildSubmissionStartedEventArgs submission)
	{
		string[] targets = submission.TargetNames?.Where(target => !string.IsNullOrWhiteSpace(target)).ToArray() ?? [];
		bool isRestoring = TryGetBooleanGlobalProperty(submission.GlobalProperties, "MSBuildIsRestoring");
		string phase = ClassifyPhase(isRestoring, targets);
		this.latestPhase = phase;
		this.manifest.ProjectDataBuildSubmissionObserved |= phase == "ProjectDataBuild";
		if (this.submissions.Count >= MaxSubmissions)
		{
			this.manifest.TruncatedSubmissionCount++;
			return;
		}

		this.phaseBySubmission[submission.SubmissionId] = phase;
		this.submissions.Add(new()
		{
			SubmissionId = submission.SubmissionId,
			Phase = phase,
			MSBuildIsRestoring = isRestoring,
			EntryProjects = submission.EntryProjectsFullPath?.Where(path => !string.IsNullOrWhiteSpace(path)).ToArray() ?? [],
			TargetNames = targets,
			Context = ConvertContext(submission.BuildEventContext),
		});
	}

	private void RecordContext(string kind, string? projectFile, BuildEventContext? context, BuildEventContext? parentContext)
	{
		if (this.contexts.Count >= MaxContexts)
		{
			this.manifest.TruncatedContextCount++;
			return;
		}

		string path = projectFile ?? string.Empty;
		string key = GetContextKey(context);
		if (key.Length > 0 && path.Length > 0)
			this.projectByContext[key] = path;
		this.contexts.Add(new()
		{
			Kind = kind,
			ProjectFilePath = path,
			Context = ConvertContext(context),
			ParentContext = ConvertContext(parentContext),
		});
	}

	private void RecordDiagnostic(BuildErrorEventArgs error)
		=> this.RecordDiagnostic(
			"Error", error.ProjectFile, error.File, error.Code, error.Message,
			error.LineNumber, error.ColumnNumber, error.BuildEventContext, emitFrame: true);

	private void RecordDiagnostic(BuildWarningEventArgs warning)
		=> this.RecordDiagnostic(
			"Warning", warning.ProjectFile, warning.File, warning.Code, warning.Message,
			warning.LineNumber, warning.ColumnNumber, warning.BuildEventContext, this.emitWarningFrames);

	private void RecordDiagnostic(
		string severity, string? projectFile, string? file, string? code, string? message,
		int line, int column, BuildEventContext? context, bool emitFrame)
	{
		(string resolvedProject, string source) = this.ResolveProject(file, projectFile, context);
		ProjectDataBuildDiagnosticRecord diagnostic = new()
		{
			Severity = severity,
			Phase = code is { Length: > 2 } &&
				code.StartsWith("NU", StringComparison.OrdinalIgnoreCase) &&
				code.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0
					? "Restore"
					: context is not null && this.phaseBySubmission.TryGetValue(context.SubmissionId, out string? phase)
						? phase
						: this.latestPhase,
			ProjectFilePath = resolvedProject,
			ProjectFilePathSource = source,
			FilePath = file ?? string.Empty,
			Code = code ?? string.Empty,
			Message = message ?? string.Empty,
			Line = line,
			Column = column,
			Context = ConvertContext(context),
		};
		int duplicate = this.diagnostics.FindIndex(existing =>
			existing.Severity.Equals(diagnostic.Severity, StringComparison.OrdinalIgnoreCase) &&
			existing.ProjectFilePath.Equals(diagnostic.ProjectFilePath, StringComparisons.Paths) &&
			existing.FilePath.Equals(diagnostic.FilePath, StringComparisons.Paths) &&
			existing.Code.Equals(diagnostic.Code, StringComparison.OrdinalIgnoreCase) &&
			existing.Line == diagnostic.Line &&
			existing.Column == diagnostic.Column &&
			existing.Message == diagnostic.Message);
		if (duplicate >= 0)
		{
			ProjectDataBuildDiagnosticRecord existing = this.diagnostics[duplicate];
			bool higherPriority =
				diagnostic.Phase == "ProjectDataBuild" && existing.Phase != "ProjectDataBuild" ||
				diagnostic.Phase == "Restore" && existing.Phase == "Unknown";
			if (higherPriority)
			{
				existing.Phase = diagnostic.Phase;
				existing.Context = diagnostic.Context;
			}

			return;
		}

		string projectKey = GetProjectKey(resolvedProject);
		int projectCount = this.diagnostics.Count(existing =>
			GetProjectKey(existing.ProjectFilePath).Equals(projectKey, StringComparison.OrdinalIgnoreCase));
		bool globalCap = this.diagnostics.Count >= MaxDiagnostics;
		bool projectCap = projectCount >= MaxDiagnosticsPerProject;
		if (globalCap || projectCap)
		{
			string? replacementProject = projectCap ? projectKey : null;
			int replacement = severity.Equals("Error", StringComparison.OrdinalIgnoreCase)
				? this.diagnostics.FindLastIndex(existing =>
					existing.Severity.Equals("Warning", StringComparison.OrdinalIgnoreCase) &&
					(replacementProject is null ||
					GetProjectKey(existing.ProjectFilePath).Equals(replacementProject, StringComparison.OrdinalIgnoreCase)))
				: -1;
			this.manifest.TruncatedDiagnosticCount++;
			if (replacement < 0)
				return;
			this.diagnostics[replacement] = diagnostic;
		}
		else
			this.diagnostics.Add(diagnostic);
		if (emitFrame)
			RunSafely(
				() => this.DiagnosticWriter.WriteLine(ProjectDataBuildDiagnosticProtocol.Encode(this.attemptId, diagnostic)),
				"ProjectDataBuild completion logger failed to emit a provisional diagnostic");
	}

	private (string Path, string Source) ResolveProject(string? file, string? projectFile, BuildEventContext? context)
	{
		if (IsProjectFilePath(file))
			return (file!, ProjectDataBuildDiagnosticRecord.FileProjectPathSource);
		if (IsProjectFilePath(projectFile))
			return (projectFile!, ProjectDataBuildDiagnosticRecord.ProjectFileProjectPathSource);
		if (this.projectByContext.TryGetValue(GetContextKey(context), out string? contextProject))
			return (contextProject, ProjectDataBuildDiagnosticRecord.ContextProjectPathSource);
		return (projectFile ?? string.Empty, ProjectDataBuildDiagnosticRecord.UnknownProjectPathSource);
	}

	private void WriteEvidence()
	{
		if (this.eventSource is null)
			return;

		RunSafely(
			() =>
			{
				this.manifest.Submissions = [.. this.submissions];
				this.manifest.Contexts = [.. this.contexts];
				this.manifest.Diagnostics = [.. this.diagnostics];
				string json = JsonSerializer.Serialize(this.manifest,
					ProjectDataBuildJsonSerializerContext.Default.ProjectDataBuildAttemptManifest);
				ProjectDataEvidenceFile.WriteText(
					ProjectDataBuildAttemptManifest.GetManifestFilePath(this.receiptDirectory),
					json,
					compareExisting: false);
				ProjectDataBuildReceipt.WriteAggregateCompletion(this.receiptDirectory, this.attemptId);
			},
			"ProjectDataBuild completion logger failed to write evidence");
	}

	private static bool TryParseParameters(string? parameters, out string receiptDirectory, out string attemptId, out bool emitWarningFrames)
	{
		receiptDirectory = attemptId = string.Empty;
		emitWarningFrames = false;
		string[] parts = parameters?.Split(';') ?? [];
		if (parts.Length is < 2 or > 3 ||
			(parts.Length == 3 && !bool.TryParse(parts[2], out emitWarningFrames)))
			return false;

		try
		{
			receiptDirectory = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
			attemptId = parts[1];
			return receiptDirectory.Length > 0 && attemptId.Length > 0;
		}
		catch (FormatException)
		{
			return false;
		}
	}

	// In folded builds, ProjectDataBuild owns non-NuGet diagnostics.
	private static string ClassifyPhase(bool isRestoring, IReadOnlyList<string> targets)
		=> targets.Any(target => target.Equals("ProjectDataBuild", StringComparison.OrdinalIgnoreCase))
			? "ProjectDataBuild"
			: isRestoring || targets.Any(target => target.Equals("Restore", StringComparison.OrdinalIgnoreCase))
				? "Restore"
				: "Unknown";

	private static bool TryGetBooleanGlobalProperty(IReadOnlyDictionary<string, string?>? properties, string name)
		=> bool.TryParse(
			properties?.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value,
			out bool result) && result;

	private static ProjectDataBuildEventContextRecord? ConvertContext(BuildEventContext? context)
		=> context is null
			? null
			: new()
			{
				NodeId = context.NodeId,
				ProjectContextId = context.ProjectContextId,
				ProjectInstanceId = context.ProjectInstanceId,
				TargetId = context.TargetId,
				TaskId = context.TaskId,
				SubmissionId = context.SubmissionId,
				EvaluationId = context.EvaluationId,
				BuildRequestId = context.BuildRequestId,
			};

	private static string GetContextKey(BuildEventContext? context)
		=> context is null
			? string.Empty
			: $"{context.NodeId}:{context.ProjectContextId}:{context.ProjectInstanceId}:{context.SubmissionId}:{context.EvaluationId}:{context.BuildRequestId}";

	private static string GetProjectKey(string path)
		=> path.Length == 0 ? "<global>" : path;

	private static bool IsProjectFilePath(string? path)
		=> ProjectExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

	private static void RunSafely(Action action, string errorMessage)
	{
		try
		{
			action();
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"{errorMessage}: {ex.Message}");
		}
	}

	private static void TryWriteLoggerError(string message)
	{
		try
		{
			Console.Error.WriteLine(message);
		}
		catch
		{
		}
	}
}

public sealed class GetProjectDataCachePathTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	[Output]
	public string CachePath { get; set; } = string.Empty;

	[Output]
	public string UnsupportedMarkerPath { get; set; } = string.Empty;

	public override bool Execute()
		=> ProjectDataTaskExecution.Run(
			() =>
			{
				this.CachePath = UserFolderCachePath.Compute(this.ProjectFilePath);
				this.UnsupportedMarkerPath = UnsupportedProjectDataMarker.GetMarkerFilePath(this.ProjectFilePath);
			},
			ProjectDataEvidenceFile.IsRecoverable,
			ex => this.Log.LogWarning("ProjectData: failed to resolve user-cache path for {0}: {1}", this.ProjectFilePath, ex.Message),
			errorResult: true);
}

public sealed class WriteUnsupportedProjectDataMarkerTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public string Reason { get; set; } = string.Empty;

	[Output]
	public string MarkerPath { get; set; } = string.Empty;

	public override bool Execute()
		=> ProjectDataTaskExecution.Run(
			() =>
			{
				string cachePath = UserFolderCachePath.Compute(this.ProjectFilePath);
				if (File.Exists(cachePath))
					File.Delete(cachePath);
				this.MarkerPath = UnsupportedProjectDataMarker.Write(this.ProjectFilePath, this.Reason);
				this.Log.LogMessage(
					MessageImportance.Low,
					"ProjectData: recorded unsupported marker for {0}: {1} ({2})",
					this.ProjectFilePath,
					this.MarkerPath,
					this.Reason);
			},
			IsRecoverableMarkerWriteException,
			ex => this.Log.LogWarning("ProjectData: failed to write unsupported marker for {0}: {1}", this.ProjectFilePath, ex.Message),
			errorResult: true);

	private static bool IsRecoverableMarkerWriteException(Exception ex)
		=> ProjectDataEvidenceFile.IsRecoverable(ex);
}

public sealed class WriteProjectDataBuildReceiptTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ReceiptDirectory { get; set; } = string.Empty;

	[Required]
	public string AttemptId { get; set; } = string.Empty;

	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	public override bool Execute()
		=> ProjectDataTaskExecution.Run(
			() =>
			{
				string path = ProjectDataBuildReceipt.Write(this.ReceiptDirectory, this.AttemptId, this.ProjectFilePath);
				this.Log.LogMessage(MessageImportance.Low, "ProjectData: wrote completed receipt for {0}: {1}", this.ProjectFilePath, path);
			},
			IsNonFatal,
			ex => this.Log.LogError(
				"ProjectData: failed to write completed receipt for {0} in attempt {1}: {2}",
				this.ProjectFilePath,
				this.AttemptId,
				ex.Message),
			errorResult: false);

	private static bool IsNonFatal(Exception ex)
		=> ex is not OutOfMemoryException and not StackOverflowException;
}

public sealed class GetProjectDataBuildProjectIdTask : Microsoft.Build.Utilities.Task
{
	[Required]
	public string ProjectFilePath { get; set; } = string.Empty;

	[Output]
	public string ProjectId { get; set; } = string.Empty;

	public override bool Execute()
		=> ProjectDataTaskExecution.Run(
			() =>
			{
				string path = ProjectDataBuildReceipt.GetReceiptFilePath(Path.GetTempPath(), this.ProjectFilePath);
				this.ProjectId = Path.GetFileNameWithoutExtension(path);
			},
			ex => ex is not OutOfMemoryException and not StackOverflowException,
			ex => this.Log.LogError("ProjectData: failed to compute the build-attempt project identity for {0}: {1}", this.ProjectFilePath, ex.Message),
			errorResult: false);
}

internal static class ProjectDataTaskExecution
{
	internal static bool Run(Action action, Func<Exception, bool> filter, Action<Exception> onError, bool errorResult)
	{
		try
		{
			action();
			return true;
		}
		catch (Exception ex) when (filter(ex))
		{
			onError(ex);
			return errorResult;
		}
	}
}

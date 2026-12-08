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
	private bool initialized;
	private bool emitWarningFrames;
	private IEventSource? eventSource;

	public LoggerVerbosity Verbosity { get; set; } = LoggerVerbosity.Quiet;

	public string? Parameters { get; set; }

	internal TextWriter DiagnosticWriter { get; set; } = Console.Error;

	public void Initialize(IEventSource eventSource)
	{
		try
		{
			ArgumentNullException.ThrowIfNull(eventSource);
			if (!TryParseParameters(this.Parameters, out this.receiptDirectory, out this.attemptId, out this.emitWarningFrames))
			{
				TryWriteLoggerError("ProjectDataBuild completion logger parameters were invalid.");
				return;
			}

			this.initialized = true;
			this.manifest.AttemptId = this.attemptId;
			this.eventSource = eventSource;
			eventSource.AnyEventRaised += this.OnAnyEventRaised;
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"ProjectDataBuild completion logger failed to initialize: {ex.Message}");
		}
	}

	public void Shutdown()
	{
		try
		{
			if (this.initialized && this.manifest.BuildCancelled && !this.manifest.BuildFinished)
				this.WriteEvidence();
			if (this.eventSource is not null)
			{
				this.eventSource.AnyEventRaised -= this.OnAnyEventRaised;
				this.eventSource = null;
			}
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"ProjectDataBuild completion logger failed during shutdown: {ex.Message}");
		}
	}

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
			Phase = IsNuGetDiagnosticCode(code) ? "Restore" : this.GetPhase(context),
			ProjectFilePath = resolvedProject,
			ProjectFilePathSource = source,
			FilePath = file ?? string.Empty,
			Code = code ?? string.Empty,
			Message = message ?? string.Empty,
			Line = line,
			Column = column,
			Context = ConvertContext(context),
		};
		int duplicate = this.diagnostics.FindIndex(existing => AreEquivalent(existing, diagnostic));
		if (duplicate >= 0)
		{
			ProjectDataBuildDiagnosticRecord existing = this.diagnostics[duplicate];
			if (PhasePriority(diagnostic.Phase) > PhasePriority(existing.Phase))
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
				? this.FindWarning(replacementProject)
				: -1;
			this.manifest.TruncatedDiagnosticCount++;
			if (replacement < 0)
				return;
			this.diagnostics[replacement] = diagnostic;
		}
		else
			this.diagnostics.Add(diagnostic);
		if (emitFrame)
			this.EmitDiagnostic(diagnostic);
	}

	private int FindWarning(string? projectKey)
		=> this.diagnostics.FindLastIndex(existing =>
			existing.Severity.Equals("Warning", StringComparison.OrdinalIgnoreCase) &&
			(projectKey is null ||
			GetProjectKey(existing.ProjectFilePath).Equals(projectKey, StringComparison.OrdinalIgnoreCase)));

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

	private static bool AreEquivalent(ProjectDataBuildDiagnosticRecord left, ProjectDataBuildDiagnosticRecord right)
		=> left.Severity.Equals(right.Severity, StringComparison.OrdinalIgnoreCase) &&
			left.ProjectFilePath.Equals(right.ProjectFilePath, StringComparisons.Paths) &&
			left.FilePath.Equals(right.FilePath, StringComparisons.Paths) &&
			left.Code.Equals(right.Code, StringComparison.OrdinalIgnoreCase) &&
			left.Line == right.Line &&
			left.Column == right.Column &&
			left.Message == right.Message;

	private static int PhasePriority(string phase)
		=> phase.Equals("ProjectDataBuild", StringComparison.OrdinalIgnoreCase)
			? 2
			: phase.Equals("Restore", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

	private void EmitDiagnostic(ProjectDataBuildDiagnosticRecord diagnostic)
	{
		try
		{
			this.DiagnosticWriter.WriteLine(ProjectDataBuildDiagnosticProtocol.Encode(this.attemptId, diagnostic));
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"ProjectDataBuild completion logger failed to emit a provisional diagnostic: {ex.Message}");
		}
	}

	private string GetPhase(BuildEventContext? context)
		=> context is not null && this.phaseBySubmission.TryGetValue(context.SubmissionId, out string? phase)
			? phase
			: this.latestPhase;

	private void WriteEvidence()
	{
		if (!this.initialized)
			return;
		try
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
		}
		catch (Exception ex)
		{
			TryWriteLoggerError($"ProjectDataBuild completion logger failed to write evidence: {ex.Message}");
		}
	}

	private static bool TryParseParameters(string? parameters, out string receiptDirectory, out string attemptId, out bool emitWarningFrames)
	{
		receiptDirectory = attemptId = string.Empty;
		emitWarningFrames = false;
		string[] parts = parameters?.Split(';') ?? [];
		if (parts.Length is < 2 or > 3 ||
			(parts.Length == 3 && !bool.TryParse(parts[2], out emitWarningFrames)))
		{
			return false;
		}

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

	private static string ClassifyPhase(bool isRestoring, IReadOnlyList<string> targets)
	{
		if (targets.Any(target => target.Equals("ProjectDataBuild", StringComparison.OrdinalIgnoreCase)))
			return "ProjectDataBuild";
		if (isRestoring || targets.Any(target => target.Equals("Restore", StringComparison.OrdinalIgnoreCase)))
			return "Restore";
		return "Unknown";
	}

	private static bool TryGetBooleanGlobalProperty(IReadOnlyDictionary<string, string?>? properties, string name)
	{
		if (properties is null)
			return false;
		if (!properties.TryGetValue(name, out string? value))
			value = properties.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
		return bool.TryParse(value, out bool result) && result;
	}

	private static bool IsNuGetDiagnosticCode(string? code)
		=> code is { Length: > 2 } &&
			code.StartsWith("NU", StringComparison.OrdinalIgnoreCase) &&
			code.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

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

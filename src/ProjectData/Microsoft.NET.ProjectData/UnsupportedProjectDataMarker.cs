// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData;

public static class UnsupportedProjectDataMarker
{
	public const int SchemaVersion = 1;
	public const int RulesVersion = 2;
	private static readonly string[] AncestorInputFileNames =
		["Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "global.json"];

	public static string GetMarkerFilePath(string projectFilePath) => UserFolderCachePath.Compute(projectFilePath) + ".unsupported";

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
			if (!ProjectDataEvidenceFile.HasVersion(values, "version", SchemaVersion) ||
				!ProjectDataEvidenceFile.HasVersion(values, "rulesVersion", RulesVersion) ||
				!values.TryGetValue("project", out string? project) ||
				!ProjectDataEvidenceFile.PathsEqual(project, projectFilePath) ||
				values.GetValueOrDefault("projectFingerprint") != projectFingerprint ||
				values.GetValueOrDefault("inputsFingerprint") != inputsFingerprint)
				return false;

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
		catch (Exception ex) when (ProjectDataEvidenceFile.IsRecoverable(ex))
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
		catch (Exception ex) when (ProjectDataEvidenceFile.IsRecoverable(ex))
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

		cancellationToken.ThrowIfCancellationRequested();
		return ProjectDataEvidenceFile.HashText(string.Concat(inputs
			.OrderBy(input => input, ProjectDataEvidenceFile.PathComparer)
			.Select(input =>
				$"{ProjectDataEvidenceFile.NormalizePath(input)}{Environment.NewLine}" +
				$"{ProjectDataEvidenceFile.HashFile(input, cancellationToken)}{Environment.NewLine}")));
	}

}

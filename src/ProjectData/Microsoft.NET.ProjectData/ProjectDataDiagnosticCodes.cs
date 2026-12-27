// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData;

/// <summary>
/// Structured MSBuild diagnostic codes emitted by ProjectData targets and tasks.
/// </summary>
public static class ProjectDataDiagnosticCodes
{
	/// <summary>
	/// Restore outputs (<c>project.assets.json</c> or NuGet generated <c>.props</c>/<c>.targets</c>) are missing.
	/// </summary>
	public const string MissingRestoreOutputs = "PD0001";

	/// <summary>
	/// NuGet generated <c>.props</c> exist on disk but were not imported into the current MSBuild evaluation.
	/// </summary>
	public const string RestoreImportsNotLoaded = "PD0002";

	/// <summary>
	/// Evaluated package references, central transitive pins, package folders, or <c>project.assets.json</c>
	/// do not agree with the restore graph.
	/// </summary>
	public const string RestoreGraphValidationFailed = "PD0003";

	/// <summary>
	/// Required metadata or framework reference assemblies were not resolved.
	/// </summary>
	public const string MissingFrameworkReferences = "PD0004";
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

public sealed class ProjectDataSnapshot(
	string projectPath,
	ImmutableDictionary<string, string> dimensions,
	KeyValueCollection properties,
	ImmutableDictionary<string, ImmutableArray<ProjectDataItem>> itemsByType,
	bool isPrimary,
	bool lastDesignTimeBuildSucceeded,
	ImmutableArray<string> capabilities = default)
{
	public string ProjectPath { get; } = projectPath;

	public ImmutableDictionary<string, string> Dimensions { get; } = dimensions;

	public KeyValueCollection Properties { get; } = properties;

	public ImmutableDictionary<string, ImmutableArray<ProjectDataItem>> ItemsByType { get; } = itemsByType;

	public bool IsPrimary { get; } = isPrimary;

	public bool LastDesignTimeBuildSucceeded { get; } = lastDesignTimeBuildSucceeded;

	public ImmutableArray<string> Capabilities { get; } = capabilities.IsDefault ? [] : capabilities;
}

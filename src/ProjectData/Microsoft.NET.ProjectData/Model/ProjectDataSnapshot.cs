// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

public sealed class ProjectDataSnapshot
{
	public ProjectDataSnapshot(
		string projectPath,
		ImmutableDictionary<string, string> dimensions,
		KeyValueCollection properties,
		ImmutableDictionary<string, ImmutableArray<ProjectDataItem>> itemsByType,
		bool isPrimary,
		bool lastDesignTimeBuildSucceeded,
		ImmutableArray<string> capabilities = default)
	{
		(this.ProjectPath, this.Dimensions, this.Properties, this.ItemsByType, this.IsPrimary, this.LastDesignTimeBuildSucceeded) =
			(projectPath, dimensions, properties, itemsByType, isPrimary, lastDesignTimeBuildSucceeded);
		this.Capabilities = capabilities.IsDefault ? [] : capabilities;
	}

	public string ProjectPath { get; }

	public ImmutableDictionary<string, string> Dimensions { get; }

	public KeyValueCollection Properties { get; }

	public ImmutableDictionary<string, ImmutableArray<ProjectDataItem>> ItemsByType { get; }

	public bool IsPrimary { get; }

	public bool LastDesignTimeBuildSucceeded { get; }

	public ImmutableArray<string> Capabilities { get; }
}

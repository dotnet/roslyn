// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData;

public readonly struct ProjectDataItem
{
	public ProjectDataItem(string itemSpec, KeyValueCollection metadata)
		=> (this.ItemSpec, this.Metadata) = (itemSpec, metadata);

	public string ItemSpec { get; }

	public KeyValueCollection Metadata { get; }
}

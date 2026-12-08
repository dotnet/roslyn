// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData;

public sealed record CachedProjectReference
{
	public required string FilePath { get; init; }

	public bool? ReferenceOutputAssembly { get; init; }
}

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;

namespace Microsoft.NET.ProjectData;

public static class StringComparers
{
	public static StringComparer ItemType { get; } = StringComparer.OrdinalIgnoreCase;

	public static StringComparer ItemMetadataName { get; } = StringComparer.OrdinalIgnoreCase;

	public static StringComparer PropertyName { get; } = StringComparer.OrdinalIgnoreCase;

	public static StringComparer Capabilities { get; } = StringComparer.OrdinalIgnoreCase;

	public static StringComparer ItemSpec { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

	public static StringComparer Paths { get; } = OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}

public static class StringComparisons
{
	public static StringComparison ItemType => StringComparison.OrdinalIgnoreCase;

	public static StringComparison ItemMetadataName => StringComparison.OrdinalIgnoreCase;

	public static StringComparison PropertyName => StringComparison.OrdinalIgnoreCase;

	public static StringComparison Paths { get; } = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
}

public sealed class StringPool
{
	private readonly ConcurrentDictionary<string, string> values = new(StringComparer.Ordinal);
	private readonly Action? onGetOrAdd;

	public StringPool()
		: this(onGetOrAdd: null)
	{
	}

	internal StringPool(Action? onGetOrAdd)
		=> this.onGetOrAdd = onGetOrAdd;

	public string GetOrAdd(string value)
	{
		this.onGetOrAdd?.Invoke();
		return this.values.GetOrAdd(value, static value => value);
	}
}

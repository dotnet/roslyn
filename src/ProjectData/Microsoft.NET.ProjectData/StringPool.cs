// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Concurrent;

namespace Microsoft.NET.ProjectData;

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

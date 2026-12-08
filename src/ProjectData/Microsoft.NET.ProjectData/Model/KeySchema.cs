// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

namespace Microsoft.NET.ProjectData;

public sealed class KeySchema
{
	private readonly Dictionary<string, int> keyToIndex;
	private readonly string[] keys;

	public KeySchema(IReadOnlyList<string> keys)
		: this(keys, StringComparers.PropertyName)
	{
	}

	public KeySchema(IReadOnlyList<string> keys, StringComparer comparer)
	{
		this.keys = new string[keys.Count];
		this.keyToIndex = new(keys.Count, comparer);
		for (int i = 0; i < keys.Count; i++)
		{
			this.keys[i] = keys[i];
			this.keyToIndex[keys[i]] = i;
		}
	}

	public int Count => this.keys.Length;

	public string GetKey(int index) => this.keys[index];

	public bool TryGetIndex(string key, out int index) => this.keyToIndex.TryGetValue(key, out index);

	public int GetIndexOrNegativeOne(string key) => this.keyToIndex.TryGetValue(key, out int index) ? index : -1;
}

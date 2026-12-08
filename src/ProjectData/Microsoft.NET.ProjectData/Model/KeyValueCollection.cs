// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System.Collections.Immutable;

namespace Microsoft.NET.ProjectData;

public readonly struct KeyValueCollection(
	KeySchema schema,
	ImmutableArray<string?> values)
{
	public static KeyValueCollection Empty { get; } = new(new KeySchema([]), []);

	public KeySchema Schema => schema;

	public bool IsEmpty => values.IsEmpty;

	private ImmutableArray<string?> Values => values;

	public bool TryGetValue(string key, out string? value)
	{
		if (schema.TryGetIndex(key, out int index) && index < values.Length && values[index] is string found)
		{
			value = found;
			return true;
		}

		value = null;
		return false;
	}

	public string? this[string key] => this.TryGetValue(key, out string? value) ? value : null;

	public Enumerator GetEnumerator() => new(this);

	public Dictionary<string, string> ToDictionary()
	{
		Dictionary<string, string> result = new(StringComparers.PropertyName);
		for (int i = 0; i < values.Length; i++)
		{
			if (values[i] is string value)
				result[schema.GetKey(i)] = value;
		}

		return result;
	}

	public struct Enumerator
	{
		private readonly KeyValueCollection collection;
		private int index;

		internal Enumerator(KeyValueCollection collection)
		{
			this.collection = collection;
			this.index = -1;
		}

		public KeyValuePair<string, string> Current
			=> new(this.collection.Schema.GetKey(this.index), this.collection.Values[this.index]!);

		public bool MoveNext()
		{
			while (++this.index < this.collection.Values.Length)
			{
				if (this.collection.Values[this.index] is not null)
					return true;
			}

			return false;
		}
	}
}

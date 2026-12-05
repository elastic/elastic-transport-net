// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Elastic.Transport;

/// <summary>
/// Remembers the values built for the last few keys, found by the reference of the key. It is for values that are costly enough
/// to build that a caller who passes the same key again should not pay twice (the bound configuration of a per request
/// configuration that is kept and reused), and that are not worth keeping for a caller who passes a new key every time.
/// </summary>
/// <remarks>
/// A <see cref="ConditionalWeakTable{TKey,TValue}"/> does the first job but not the second: every key costs it an entry and a
/// dependent handle, and the table can only drop what the garbage collector has found dead, which for an entry that has
/// lived through a few collections means a full collection. A caller that built a new configuration for each request filled
/// the heap with them (some 25 bytes a request, and a table array on the large object heap each time the table was rebuilt)
/// until the next full collection, which at a high request rate was minutes away.
/// This keeps at most <see cref="SlotCount"/> keys, a key replacing whichever one shares its slot, so what it holds is bounded and
/// a caller that keeps using a few configurations finds them again.
/// </remarks>
internal sealed class RecentValues<TKey, TValue>
	where TKey : class
	where TValue : class
{
	// a power of two, so a slot is a mask of the hash
	private const int SlotCount = 32;

	private sealed class Entry(TKey key, TValue value)
	{
		public readonly TKey Key = key;
		public readonly TValue Value = value;
	}

	private readonly Entry?[] _slots = new Entry?[SlotCount];

	public TValue GetValue(TKey key, Func<TKey, TValue> create)
	{
		var slot = RuntimeHelpers.GetHashCode(key) & (SlotCount - 1);
		var entry = Volatile.Read(ref _slots[slot]);
		if (entry is not null && ReferenceEquals(entry.Key, key))
			return entry.Value;

		// two callers that miss together each build a value; both are right and the later one is kept
		var value = create(key);
		Volatile.Write(ref _slots[slot], new Entry(key, value));
		return value;
	}
}

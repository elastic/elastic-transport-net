// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>A pool's cursor is a counter that only goes up: after 2^31 views it wraps, and the view must still start on a node.</summary>
public class NodePoolCursorTests
{
	private sealed class StartsNearTheEnd : StaticNodePool
	{
		public StartsNearTheEnd(Uri[] uris) : base(uris, randomize: false) => GlobalCursor = int.MaxValue - 2;
	}

	// the sticky pools are sealed: set their cursor where the base class keeps it
	private static StickyNodePool StickyNearTheEnd(Uri[] uris)
	{
		var pool = new StickyNodePool(uris);
		typeof(StaticNodePool).GetField("_globalCursor", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(
			pool,
			int.MaxValue - 2
		);
		return pool;
	}

	private static Uri[] Uris => Enumerable.Range(0, 5).Select(i => new Uri($"http://node{i}:9200")).ToArray();

	[Test]
	public void AStaticPoolKeepsYieldingAllItsNodesAcrossTheWrap()
	{
		var pool = new StartsNearTheEnd(Uris);

		for (var i = 0; i < 10; i++)
			_ = pool.CreateView().ToList().Should().HaveCount(5, $"view {i}, around the wrap of the cursor");
	}

	[Test]
	public void AStaticPoolRetriesADeadNodeAcrossTheWrap()
	{
		var pool = new StartsNearTheEnd(Uris);
		foreach (var node in pool.Nodes)
			node.MarkDead(DateTimeOffset.UtcNow.AddHours(1));

		for (var i = 0; i < 10; i++)
			_ = pool.CreateView().ToList().Should().HaveCount(1, $"view {i}, around the wrap of the cursor");
	}

	[Test]
	public void AStickyPoolRetriesADeadNodeAcrossTheWrap()
	{
		var pool = StickyNearTheEnd(Uris);
		foreach (var node in pool.Nodes)
			node.MarkDead(DateTimeOffset.UtcNow.AddHours(1));

		for (var i = 0; i < 10; i++)
			_ = pool.CreateView(null).ToList().Should().HaveCount(1, $"view {i}, around the wrap of the cursor");
	}
}

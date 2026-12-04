// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using AwesomeAssertions;
using CsCheck;
using Elastic.Transport.VirtualizedCluster.Providers;

namespace Elastic.Transport.Properties.Tests;

/// <summary>The nodes a pool considers alive are those in rotation, or out of it only until a time that has passed, in pool order.</summary>
public class AliveNodesProperties
{
	private sealed class ExposedPool(IEnumerable<Node> nodes) : StaticNodePool(nodes, randomize: false)
	{
		public IReadOnlyList<Node> Alive => AliveNodes;
	}

	/// <summary>What a node has been through: alive, dead until some seconds from now (before or after), or handed out again after a death.</summary>
	private enum State
	{
		Alive,
		DeadFor,
		Resurrected
	}

	private static readonly Gen<(State State, int Seconds)> NodeState = Gen.Select(Gen.Int[0, 2].Select(i => (State)i), Gen.Int[-100, 100]);

	[Test]
	public void ThePoolsAliveNodesAreExactlyThoseInRotationOrDueBack() =>
		NodeState.Array[1, 8].Sample(
			states =>
			{
				var clock = new TestableDateTimeProvider();
				var nodes = states.Select((_, i) => new Node(new Uri($"http://node{i}:9200"))).ToList();
				var pool = new ExposedPool(nodes) { DateTimeProvider = clock };
				var now = clock.Now();
				for (var i = 0; i < states.Length; i++)
				{
					var (state, seconds) = states[i];
					if (state == State.DeadFor)
						nodes[i].MarkDead(now.AddSeconds(seconds));
					else if (state == State.Resurrected)
					{
						nodes[i].MarkDead(now.AddSeconds(seconds));
						nodes[i].Resurrect();
					}
				}

				var expected = pool.Nodes.Where(n => n.IsAlive || n.DeadUntil <= now).ToList();

				_ = pool
					.Alive
					.Should()
					.Equal(expected, "the alive nodes, in pool order, for " + string.Join(" ", states.Select(s => $"{s.State}:{s.Seconds}")));
			},
			iter: 5_000
		);

	[Test]
	public void AnAliveListIsNotChangedByWhatHappensToTheNodesAfterwards()
	{
		var clock = new TestableDateTimeProvider();
		var nodes = Enumerable.Range(0, 4).Select(i => new Node(new Uri($"http://node{i}:9200"))).ToList();
		var pool = new ExposedPool(nodes) { DateTimeProvider = clock };

		var before = pool.Alive;
		var count = before.Count;
		nodes[1].MarkDead(clock.Now().AddHours(1));
		nodes[2].MarkDead(clock.Now().AddHours(1));

		_ = before.Count.Should().Be(count, "a snapshot is a snapshot");
		_ = pool.Alive.Count.Should().Be(2);
	}
}

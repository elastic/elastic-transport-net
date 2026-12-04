// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using AwesomeAssertions;
using Elastic.Transport.VirtualizedCluster.Providers;

namespace Elastic.Transport.Tests;

/// <summary>A sniff that lists no nodes still tells the pool how the cluster is, so the pool is no longer stale.</summary>
public class EmptySniffTests
{
	[Test]
	public void ReseedingWithNoNodesRefreshesWhatThePoolKnowsAndKeepsItsNodes()
	{
		var clock = new TestableDateTimeProvider();
		var pool = new SniffingNodePool([new Uri("http://a:9200"), new Uri("http://b:9200")], randomize: false) { DateTimeProvider = clock };
		var before = pool.LastUpdate;
		clock.ChangeTime(t => t.AddHours(2));

		pool.Reseed([]);

		_ = pool.LastUpdate.Should().BeAfter(before!.Value);
		_ = pool.Nodes.Select(n => n.Uri.Host).Should().Equal("a", "b");
	}
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.VirtualizedCluster;
using static Elastic.Transport.VirtualizedCluster.Rules.TimesHelper;

namespace Elastic.Transport.Tests;

/// <summary>A rule that is valid for n calls runs for n calls, however many callers there are at once.</summary>
public class VirtualRuleTimesTests
{
	private static Elastic.Transport.VirtualizedCluster.Components.VirtualizedCluster Cluster() =>
		Virtual
			.Elasticsearch
			.Bootstrap(1)
			.ClientCalls(r => r.Fails(Times(5), 503))
			.ClientCalls(r => r.SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisablePing().ThrowExceptions(false).MaximumRetries(0));

	[Test]
	public async Task ARuleValidForFiveCallsFailsFiveCallsUnderConcurrentCallers()
	{
		for (var round = 0; round < 50; round++)
		{
			var cluster = Cluster();
			var statuses = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => cluster.ClientCall().ApiCallDetails.HttpStatusCode)));

			_ = statuses.Count(s => s == 503).Should().Be(5, $"round {round}");
		}
	}

	[Test]
	public async Task TheSameHoldsOnTheAsyncPath()
	{
		for (var round = 0; round < 50; round++)
		{
			var cluster = Cluster();
			var calls = await Task.WhenAll(
				Enumerable.Range(0, 16).Select(_ => Task.Run(async () => (await cluster.ClientCallAsync()).ApiCallDetails.HttpStatusCode))
			);

			_ = calls.Count(s => s == 503).Should().Be(5, $"round {round}");
		}
	}
}

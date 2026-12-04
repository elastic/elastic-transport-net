// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Audit;
using static Elastic.Transport.Diagnostics.Auditing.AuditEvent;

namespace Elastic.Transport.Tests;

/// <summary>
/// The virtual cluster's auditor makes a call on a synchronous and an asynchronous cluster and returns an auditor that continues on the same
/// clusters: the pool's state carries over, and the start-up hooks belong to the first call only.
/// </summary>
public class VirtualAuditorChainTests
{
	private static Auditor Start(out int[] counts)
	{
		var seen = new int[2]; // before start-up, before a call
		counts = seen;
		return new Auditor(() => Virtual.Elasticsearch.Bootstrap(2)
			.ClientCalls(r => r.SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisablePing()))
		{
			AssertPoolBeforeStartup = _ => seen[0]++,
			AssertPoolBeforeCall = _ => seen[1]++,
		};
	}

	[Test]
	public async Task TheStartupHooksRunOnceForTheChainAndTheCallHooksForEveryCall()
	{
		var auditor = Start(out var seen);

		auditor = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9200 } });
		auditor = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9201 } });
		_ = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9200 } });

		// each call runs on both clusters, the synchronous and the asynchronous one
		_ = seen[0].Should().Be(2, "the start-up hooks belong to the first call, once per cluster");
		_ = seen[1].Should().Be(6, "three calls, on two clusters");
	}

	[Test]
	public async Task TheNextAuditorContinuesOnTheSameClustersSoThePoolsRoundRobinCarriesOn()
	{
		var auditor = Start(out _);

		// the pool starts at 9200, then 9201, then 9200 again: a fresh cluster for each call would answer 9200 every time
		auditor = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9200 } });
		auditor = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9201 } });
		_ = await auditor.TraceCall(new ClientCall { { HealthyResponse, 9200 } });
	}
}

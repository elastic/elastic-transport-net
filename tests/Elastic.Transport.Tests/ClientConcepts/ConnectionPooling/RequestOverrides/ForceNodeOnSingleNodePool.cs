// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests.ClientConcepts.ConnectionPooling.RequestOverrides;

public class ForceNodeOnSingleNodePool
{
	private static readonly Uri PoolNode = new("http://pool-node:9200");
	private static readonly Uri Forced = new("http://forced-node:9201");

	[Test]
	public async Task AForcedNodeIsTheOnlyNodeCalledEvenWhenThePoolHasOne()
	{
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(PoolNode), new InMemoryRequestInvoker()));

		var forced = await transport.RequestAsync<VoidResponse>(
			new EndpointPath(HttpMethod.GET, "/"),
			null,
			null,
			new RequestConfiguration { ForceNode = Forced }
		);
		var pooled = await transport.GetAsync<VoidResponse>("/");

		_ = forced.ApiCallDetails.Uri!.Host.Should().Be(Forced.Host);
		_ = forced.ApiCallDetails.Uri!.Port.Should().Be(Forced.Port);
		_ = pooled.ApiCallDetails.Uri!.Host.Should().Be(PoolNode.Host);
	}

	[Test]
	public void ForcedNodeIsHonouredOnTheSyncPathToo()
	{
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(PoolNode), new InMemoryRequestInvoker()));

		var forced = transport.Request<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, new RequestConfiguration { ForceNode = Forced });

		_ = forced.ApiCallDetails.Uri!.Host.Should().Be(Forced.Host);
	}
}

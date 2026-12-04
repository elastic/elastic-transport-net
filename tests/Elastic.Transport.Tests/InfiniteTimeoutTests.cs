// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>An infinite timeout means no limit: it used to read as a limit that had already passed, and no node was attempted.</summary>
public class InfiniteTimeoutTests
{
	private static readonly EndpointPath Path = new(HttpMethod.GET, "/");

	private static DistributedTransport Transport(int nodes, TimeSpan? requestTimeout, TimeSpan? maxRetryTimeout = null)
	{
		var uris = Enumerable.Range(0, nodes).Select(i => new Uri($"http://127.0.0.1:{9200 + i}"));
		return new DistributedTransport(new TransportConfiguration(new StaticNodePool(uris, randomize: false), new InMemoryRequestInvoker([1]))
		{
			DisablePings = true,
			RequestTimeout = requestTimeout,
			MaxRetryTimeout = maxRetryTimeout
		});
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task AnInfiniteRequestTimeoutAttemptsTheNodeAsync(int nodes)
	{
		var response = await Transport(nodes, Timeout.InfiniteTimeSpan).RequestAsync<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public void AnInfiniteRequestTimeoutAttemptsTheNodeSync(int nodes)
	{
		var response = Transport(nodes, Timeout.InfiniteTimeSpan).Request<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task AnInfiniteMaxRetryTimeoutAloneAttemptsTheNodeAsync(int nodes)
	{
		var response = await Transport(nodes, TimeSpan.FromSeconds(30), Timeout.InfiniteTimeSpan).RequestAsync<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}
}

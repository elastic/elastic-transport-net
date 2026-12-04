// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>A response holds the details of its own call, so it is never an instance that another call can overwrite.</summary>
public class VoidResponseIsPerCallTests
{
	// the response builder only runs when there is a body, which is how a real server answers
	private static readonly byte[] Body = "{\"acknowledged\":true}"u8.ToArray();

	[Test]
	public void EachCallGetsItsOwnVoidResponse()
	{
		using var config = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker(Body));
		var transport = new DistributedTransport(config);

		var first = transport.Get<VoidResponse>("/");
		var second = transport.Get<VoidResponse>("/");

		_ = second.Should().NotBeSameAs(first);
		_ = first.ApiCallDetails.Should().NotBeSameAs(second.ApiCallDetails);
		_ = first.Should().NotBeSameAs(VoidResponse.Default);
	}

	[Test]
	public async Task ConcurrentCallsEachSeeTheirOwnStatusCode()
	{
		// two invokers answering differently, at once, through the same response type
		using var ok = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker(Body, 200))
		{
			ThrowExceptions = false
		};
		using var unavailable = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9201")), new InMemoryRequestInvoker(Body, 503))
		{
			ThrowExceptions = false
		};
		var transports = new[] { new DistributedTransport(ok), new DistributedTransport(unavailable) };

		var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(w => Task.Run(() =>
		{
			var wrong = 0;
			for (var i = 0; i < 5_000; i++)
			{
				var which = (w + i) % 2;
				var response = transports[which].Get<VoidResponse>("/");
				if (response.ApiCallDetails.HttpStatusCode != (which == 0 ? 200 : 503))
					wrong++;
			}
			return wrong;
		})));

		_ = results.Sum().Should().Be(0, "a call's response must report its own status, not another call's");
	}
}

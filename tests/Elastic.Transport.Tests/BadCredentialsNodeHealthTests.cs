// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>A node that answers 401 is up: wrong credentials must not take it, or the pool, out of rotation.</summary>
public class BadCredentialsNodeHealthTests
{
	private static (DistributedTransport, StaticNodePool) Transport()
	{
		var pool = new StaticNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201"), new Uri("http://127.0.0.1:9202")], randomize: false);
		return (new DistributedTransport(new TransportConfiguration(pool, new InMemoryRequestInvoker(null, statusCode: 401))
		{
			DisablePings = true,
			ThrowExceptions = false
		}), pool);
	}

	[Test]
	public async Task NoNodeIsMarkedDeadBecauseOfA401Async()
	{
		var (transport, pool) = Transport();

		for (var i = 0; i < 5; i++)
			_ = (await transport.GetAsync<VoidResponse>("/")).ApiCallDetails.HttpStatusCode.Should().Be(401);

		_ = pool.Nodes.Should().OnlyContain(n => n.IsAlive);
	}

	[Test]
	public void NoNodeIsMarkedDeadBecauseOfA401Sync()
	{
		var (transport, pool) = Transport();

		for (var i = 0; i < 5; i++)
			_ = transport.Get<VoidResponse>("/").ApiCallDetails.HttpStatusCode.Should().Be(401);

		_ = pool.Nodes.Should().OnlyContain(n => n.IsAlive);
	}
}

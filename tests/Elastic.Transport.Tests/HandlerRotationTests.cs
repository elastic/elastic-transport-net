// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// The HttpClient handler cache does not exist on .NET Framework, which uses HttpWebRequest.
#if !NETFRAMEWORK
using System;
using System.Net.Http;
using System.Threading;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// Rotating a handler drops its whole connection pool at once. A handler that recycles its own connections one at a time
/// (SocketsHttpHandler, on modern .NET) is kept, and one that does not is still rotated so DNS changes come through.
/// </summary>
public class HandlerRotationTests
{
	private static readonly Uri Node = new("http://localhost:9200");

	private static int Rotations(bool handlerRecyclesItsConnections)
	{
		var settings = new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(50) };
		using var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler(), handlerRecyclesItsConnections);
		var bound = new BoundConfiguration(settings);
		_ = factory.CreateClient(bound);

		Thread.Sleep(400);
		_ = factory.CreateClient(bound);
		return factory.RemovedHandlers;
	}

	[Test]
	public void AHandlerThatRecyclesItsOwnConnectionsIsKept() => _ = Rotations(handlerRecyclesItsConnections: true).Should().Be(0);

	[Test]
	public void AHandlerThatDoesNotIsRotatedSoDnsChangesComeThrough() => _ = Rotations(handlerRecyclesItsConnections: false).Should().BeGreaterThan(0);

#if NET
	[Test]
	public void TheDefaultInvokerKeepsItsSocketsHandler()
	{
		using var invoker = new HttpRequestInvoker();
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri("http://127.0.0.1:1")), invoker) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(50) });

		for (var i = 0; i < 3; i++)
		{
			_ = transport.Get<VoidResponse>("/");
			Thread.Sleep(150);
		}

		_ = invoker.RemovedHandlers.Should().Be(0);
	}
#endif
}
#endif

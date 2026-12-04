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

	// a handler is asked for every `everyMs` for `forMs`, with the refresh interval at 100 ms; the count is how many entries were removed
	private static int Removed(bool handlerRecyclesItsConnections, int everyMs, int forMs)
	{
		var settings = new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(100) };
		using var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler(), handlerRecyclesItsConnections);
		var bound = new BoundConfiguration(settings);

		var until = DateTime.UtcNow.AddMilliseconds(forMs);
		while (DateTime.UtcNow < until)
		{
			_ = factory.CreateClient(bound);
			Thread.Sleep(everyMs);
		}

		return factory.RemovedHandlers;
	}

	[Test]
	public void AHandlerThatRecyclesItsOwnConnectionsIsKeptWhileItIsInUse() => _ = Removed(handlerRecyclesItsConnections: true, everyMs: 20, forMs: 600).Should().Be(0);

	[Test]
	public void AHandlerThatDoesNotIsRotatedSoDnsChangesComeThroughEvenWhileItIsInUse() =>
		_ = Removed(handlerRecyclesItsConnections: false, everyMs: 20, forMs: 600).Should().BeGreaterThan(0);

	[Test]
	public void AHandlerNobodyAsksForAnyMoreIsLetGoEvenIfItRecyclesItsOwnConnections()
	{
		var settings = new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(100) };
		using var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler(), handlerRecyclesItsConnections: true);
		_ = factory.CreateClient(new BoundConfiguration(settings));

		var until = DateTime.UtcNow.AddSeconds(10);
		while (factory.InUseHandlers > 0 && DateTime.UtcNow < until)
			Thread.Sleep(25);

		_ = factory.InUseHandlers.Should().Be(0, "an entry that was not used for the refresh interval goes, with its connection pool");
		_ = factory.RemovedHandlers.Should().Be(1);
	}

	[Test]
	public void KeysThatDifferPerRequestDoNotAccumulate()
	{
		// a client certificate collection made for each call is a key of its own, by reference, so every call gets a handler of its own
		var settings = new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(100) };
		using var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler(), handlerRecyclesItsConnections: true);
		for (var i = 0; i < 100; i++)
			_ = factory.CreateClient(new BoundConfiguration(settings, new RequestConfiguration { ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection() }));
		_ = factory.InUseHandlers.Should().Be(100);

		var until = DateTime.UtcNow.AddSeconds(10);
		while (factory.InUseHandlers > 0 && DateTime.UtcNow < until)
			Thread.Sleep(25);

		_ = factory.InUseHandlers.Should().Be(0);
	}

#if NET
	[Test]
	public void TheDefaultInvokerKeepsItsSocketsHandler()
	{
		using var invoker = new HttpRequestInvoker();
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri("http://127.0.0.1:1")), invoker) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(50) });

		// in use: asked for more often than the refresh interval, for several of them
		for (var i = 0; i < 15; i++)
		{
			_ = transport.Get<VoidResponse>("/");
			Thread.Sleep(20);
		}

		_ = invoker.RemovedHandlers.Should().Be(0);
	}
#endif
}
#endif

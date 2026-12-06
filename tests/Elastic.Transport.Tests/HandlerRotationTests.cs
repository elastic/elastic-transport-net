// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// The HttpClient handler cache does not exist on .NET Framework, which uses HttpWebRequest.
#if !NETFRAMEWORK
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// Rotating a handler drops its whole connection pool at once. A handler that recycles its own connections one at a time
/// (SocketsHttpHandler, on modern .NET) is kept, and one that does not is still rotated so DNS changes come through.
/// </summary>
public class HandlerRotationTests
{
	private static readonly Uri Node = new("http://localhost:9200");

	// a handler is asked for every `everyMs` for `forMs`, with the refresh interval at 500 ms (a loaded machine can stretch a sleep a long way); the count is how many entries were removed
	private static int Removed(bool handlerRecyclesItsConnections, int everyMs, int forMs)
	{
		var settings = new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(500) };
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
	public void AHandlerThatRecyclesItsOwnConnectionsIsKeptWhileItIsInUse() =>
		_ = Removed(handlerRecyclesItsConnections: true, everyMs: 20, forMs: 2000).Should().Be(0);

	[Test]
	public void AHandlerThatDoesNotIsRotatedSoDnsChangesComeThroughEvenWhileItIsInUse() =>
		_ = Removed(handlerRecyclesItsConnections: false, everyMs: 20, forMs: 2000).Should().BeGreaterThan(0);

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
			_ = factory.CreateClient(new BoundConfiguration(
				settings,
				new RequestConfiguration { ClientCertificates = new System.Security.Cryptography.X509Certificates.X509CertificateCollection() }
			));
		_ = factory.InUseHandlers.Should().Be(100);

		var until = DateTime.UtcNow.AddSeconds(10);
		while (factory.InUseHandlers > 0 && DateTime.UtcNow < until)
			Thread.Sleep(25);

		_ = factory.InUseHandlers.Should().Be(0);
	}

#if NET
	[Test]
	public async Task TheDefaultInvokerKeepsItsSocketsHandlerWhileItIsInUse()
	{
		// a server that answers at once: a refused port is not fast on every platform, and a request that takes longer than the refresh interval
		// is, to the cache, a handler nobody asked for in that time
		using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
		listener.Start();
		using var stop = new CancellationTokenSource();
		_ = Task.Run(async () =>
		{
			while (!stop.IsCancellationRequested)
			{
				var client = await listener.AcceptTcpClientAsync(stop.Token);
				_ = Task.Run(async () =>
				{
					using var connection = client;
					var stream = connection.GetStream();
					var buffer = new byte[4096];
					while (await stream.ReadAsync(buffer) > 0)
						await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n{}"));
				});
			}
		});

		var node = new Uri($"http://127.0.0.1:{((System.Net.IPEndPoint)listener.LocalEndpoint).Port}");

		// The claim holds while the handler is asked for more often than the refresh interval. A machine that stalls for longer than that
		// (a shared CI runner can, for seconds) makes the handler idle to the cache, and it is then rightly let go: that run says nothing, so it is
		// run again, and only a run without such a gap is judged.
		var stalled = TimeSpan.Zero;
		for (var attempt = 0; attempt < 4; attempt++)
		{
			using var invoker = new HttpRequestInvoker();
			var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(node), invoker) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(500) });

			// in use: asked for far more often than the refresh interval, for several of them
			var longestGap = TimeSpan.Zero;
			var last = System.Diagnostics.Stopwatch.StartNew();
			for (var i = 0; i < 40; i++)
			{
				longestGap = last.Elapsed > longestGap ? last.Elapsed : longestGap;
				last.Restart();
				_ = await transport.GetAsync<VoidResponse>("/");
				await Task.Delay(30);
			}

			longestGap = last.Elapsed > longestGap ? last.Elapsed : longestGap;
			if (longestGap < TimeSpan.FromMilliseconds(400))
			{
				stop.Cancel();
				_ = invoker.RemovedHandlers.Should().Be(0);
				return;
			}

			stalled = longestGap;
		}

		stop.Cancel();
		Assert.Fail($"The machine stalled for {stalled.TotalMilliseconds:F0} ms between requests in each of 4 runs, so the test could not judge the handler.");
	}
#endif
}
#endif

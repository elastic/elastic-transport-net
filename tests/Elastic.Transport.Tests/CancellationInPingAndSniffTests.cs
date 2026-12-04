// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>A caller who cancels stops the request, wherever it is: in the call, in the ping before it, or in a sniff.</summary>
public class CancellationInPingAndSniffTests
{
	// cancels the caller's token when the call of the given kind arrives, then throws as a real invoker does
	private sealed class CancelsOn(CancellationTokenSource cts, Func<Endpoint, bool> trigger) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _ok = new();
		public int Calls;

		public ResponseFactory ResponseFactory => _ok.ResponseFactory;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new() => _ok.Request<TResponse>(endpoint, boundConfiguration, postData);

		public Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new()
		{
			_ = Interlocked.Increment(ref Calls);
			if (trigger(endpoint))
			{
				cts.Cancel();
				cancellationToken.ThrowIfCancellationRequested();
			}
			return _ok.RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);
		}

		public void Dispose()
		{ }
	}

	private static (DistributedTransport, CancelsOn, CancellationTokenSource) Transport(Func<Endpoint, bool> trigger, bool ping, bool sniffOnStartup)
	{
		var cts = new CancellationTokenSource();
		var invoker = new CancelsOn(cts, trigger);
		var pool = new SniffingNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		var config = new TransportConfiguration(
			pool,
			invoker,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{ DisablePings = !ping, SniffsOnStartup = sniffOnStartup, ThrowExceptions = false, };
		return (new DistributedTransport(config), invoker, cts);
	}

	[Test]
	public async Task CancellingDuringAPingStopsTheRequest()
	{
		var (transport, invoker, cts) = Transport(e => e.Method == HttpMethod.HEAD, ping: true, sniffOnStartup: false);

		var request = async () => await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, cts.Token);

		_ = await request.Should().ThrowAsync<Exception>();
		_ = invoker.Calls.Should().Be(1, "no other node was tried after the cancellation");
	}

	[Test]
	public async Task CancellingDuringASniffStopsTheRequest()
	{
		var (transport, invoker, cts) = Transport(e => e.Path.PathAndQuery.Contains("_nodes"), ping: false, sniffOnStartup: true);

		var request = async () => await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, cts.Token);

		_ = await request.Should().ThrowAsync<Exception>();
		_ = invoker.Calls.Should().Be(1, "the other nodes were not asked to sniff after the cancellation");
	}
}

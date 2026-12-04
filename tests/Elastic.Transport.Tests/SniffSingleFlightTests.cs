// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>
/// A pool that went stale, or a node that failed, under many concurrent requests used to make every one of those requests
/// sniff the cluster: with 200 concurrent requests, 200 sniffs. One sniff per pool is in flight at a time.
/// </summary>
public class SniffSingleFlightTests
{
	private const string SniffBody =
		"{\"cluster_name\":\"c\",\"nodes\":{\"a\":{\"name\":\"a\",\"roles\":[\"master\",\"data\",\"ingest\"],\"http\":{\"publish_address\":\"127.0.0.1:9200\"},\"settings\":{}}}}";

	private sealed class CountingInvoker(IRequestInvoker good, IRequestInvoker bad, int badPort, TimeSpan sniffTime) : IRequestInvoker
	{
		private int _sniffs;
		public int Sniffs => Volatile.Read(ref _sniffs);

		public ResponseFactory ResponseFactory => good.ResponseFactory;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new()
		{
			if (IsSniff(endpoint))
				Thread.Sleep(sniffTime);
			return Pick(endpoint).Request<TResponse>(endpoint, boundConfiguration, postData);
		}

		public async Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new()
		{
			if (IsSniff(endpoint))
				await Task.Delay(sniffTime, cancellationToken).ConfigureAwait(false);
			return await Pick(endpoint).RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken).ConfigureAwait(false);
		}

		private bool IsSniff(Endpoint endpoint)
		{
			var sniff = endpoint.Path.PathAndQuery.Contains("_nodes");
			if (sniff)
				_ = Interlocked.Increment(ref _sniffs);
			return sniff;
		}

		private IRequestInvoker Pick(Endpoint endpoint) => endpoint.Node.Uri.Port == badPort ? bad : good;

		public void Dispose()
		{ }
	}

	private static CountingInvoker Invoker() =>
		new(new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(SniffBody)), new InMemoryRequestInvoker(null, 503), badPort: 9201, TimeSpan.FromMilliseconds(200));

	private static Uri[] Seeds => [new("http://127.0.0.1:9200"), new("http://127.0.0.1:9201")];

	[Test]
	public async Task ConcurrentRequestsOnAStalePoolSniffOnce()
	{
		var invoker = Invoker();
		var config = new TransportConfiguration(
			new SniffingNodePool(Seeds, randomize: false),
			invoker,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{ SniffsOnStartup = false, SniffsOnConnectionFault = false, SniffInformationLifeSpan = TimeSpan.FromSeconds(2), DisablePings = true, };
		var transport = new DistributedTransport(config);

		await Task.Delay(TimeSpan.FromMilliseconds(2200)); // the pool's seed nodes are now older than the sniff life span

		var responses = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(() => transport.GetAsync<VoidResponse>("/"))));

		_ = responses.Should().OnlyContain(r => r.ApiCallDetails.HasSuccessfulStatusCode);
		_ = invoker.Sniffs.Should().Be(1);
	}

	[Test]
	public async Task ConcurrentRequestsFailingOnTheSameNodeSniffOnce()
	{
		var invoker = Invoker();
		var config = new TransportConfiguration(
			new SniffingNodePool(Seeds, randomize: false),
			invoker,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{ SniffsOnStartup = false, SniffsOnConnectionFault = true, DisablePings = true, };
		var transport = new DistributedTransport(config);

		var responses = await Task.WhenAll(Enumerable.Range(0, 100).Select(_ => Task.Run(() => transport.GetAsync<VoidResponse>("/"))));

		_ = responses.Should().OnlyContain(r => r.ApiCallDetails.HasSuccessfulStatusCode);
		_ = invoker.Sniffs.Should().BeLessThanOrEqualTo(3);
	}
}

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

/// <summary>Refreshing the topology is housekeeping: when it fails, the request still goes to the nodes that are known.</summary>
public class FailedStaleSniffTests
{
	private sealed class SniffsFail(IRequestInvoker good, IRequestInvoker failing) : IRequestInvoker
	{
		public ResponseFactory ResponseFactory => good.ResponseFactory;

		private IRequestInvoker Pick(Endpoint e) => e.Path.PathAndQuery.Contains("_nodes") ? failing : good;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData) where TResponse : TransportResponse, new() =>
			Pick(endpoint).Request<TResponse>(endpoint, boundConfiguration, postData);

		public Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new() =>
			Pick(endpoint).RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);

		public void Dispose() { }
	}

	private static DistributedTransport Transport()
	{
		var pool = new SniffingNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		var config = new TransportConfiguration(pool, new SniffsFail(new InMemoryRequestInvoker(), new InMemoryRequestInvoker(null, statusCode: 503)),
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
		{
			SniffsOnStartup = false,
			SniffsOnConnectionFault = false,
			SniffInformationLifeSpan = TimeSpan.FromMilliseconds(1),
			DisablePings = true,
		};
		return new DistributedTransport(config);
	}

	[Test]
	public async Task AFailedSniffOfAStaleClusterDoesNotFailTheRequestAsync()
	{
		var transport = Transport();
		await Task.Delay(20);

		var response = await transport.GetAsync<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = transport.Configuration.NodePool.Nodes.Should().OnlyContain(n => n.IsAlive, "no node was contacted, so none failed");
	}

	[Test]
	public async Task AFailedSniffOfAStaleClusterDoesNotFailTheRequestSync()
	{
		var transport = Transport();
		await Task.Delay(20);

		var response = transport.Get<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = transport.Configuration.NodePool.Nodes.Should().OnlyContain(n => n.IsAlive);
	}
}

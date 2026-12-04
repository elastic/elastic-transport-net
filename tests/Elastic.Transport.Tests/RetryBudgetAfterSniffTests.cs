// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>
/// The default retry budget is the size of the pool. A pool that starts with one seed node and sniffs the rest of the cluster must retry
/// across those nodes, not carry the budget of the seed it started with.
/// </summary>
public class RetryBudgetAfterSniffTests
{
	private const string ThreeNodes = "{\"cluster_name\":\"c\",\"nodes\":{" +
		"\"a\":{\"name\":\"a\",\"roles\":[\"master\",\"data\"],\"http\":{\"publish_address\":\"127.0.0.1:9200\"},\"settings\":{}}," +
		"\"b\":{\"name\":\"b\",\"roles\":[\"master\",\"data\"],\"http\":{\"publish_address\":\"127.0.0.1:9201\"},\"settings\":{}}," +
		"\"c\":{\"name\":\"c\",\"roles\":[\"master\",\"data\"],\"http\":{\"publish_address\":\"127.0.0.1:9202\"},\"settings\":{}}}}";

	// the first node answers 503 to requests, the others are healthy, and a sniff answers with all three nodes
	private sealed class FirstNodeUnavailable : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _ok = new();
		private readonly InMemoryRequestInvoker _unavailable = new(null, statusCode: 503);
		private readonly InMemoryRequestInvoker _sniff = new(Encoding.UTF8.GetBytes(ThreeNodes));

		public ResponseFactory ResponseFactory => _ok.ResponseFactory;

		private IRequestInvoker Pick(Endpoint e) => e.Path.PathAndQuery.Contains("_nodes") ? _sniff : e.Node.Uri.Port == 9200 ? _unavailable : _ok;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new() => Pick(endpoint).Request<TResponse>(endpoint, boundConfiguration, postData);

		public Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new() => Pick(endpoint).RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);

		public void Dispose()
		{ }
	}

	private static DistributedTransport Transport() =>
		new(new TransportConfiguration(
			new SniffingNodePool([new Uri("http://127.0.0.1:9200")], randomize: false),
			new FirstNodeUnavailable(),
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{ SniffsOnStartup = true, SniffsOnConnectionFault = false, DisablePings = true, ThrowExceptions = false, });

	[Test]
	public async Task ASeededPoolThatSniffedThreeNodesFailsOverAcrossThem()
	{
		var response = await Transport().GetAsync<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = response.ApiCallDetails.Uri!.Port.Should().NotBe(9200);
	}

	[Test]
	public void TheSameOnTheSyncPath()
	{
		var response = Transport().Get<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = response.ApiCallDetails.Uri!.Port.Should().NotBe(9200);
	}
}

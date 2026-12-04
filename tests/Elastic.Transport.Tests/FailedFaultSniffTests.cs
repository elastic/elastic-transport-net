// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>When a node fails and the sniff that follows fails too, the request goes on to the next node: the topology refresh is housekeeping.</summary>
public class FailedFaultSniffTests
{
	// 9200 answers 503 to everything, every sniff fails, and 9201 is healthy
	private sealed class FirstNodeDownAndSniffsFail : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _ok = new();
		private readonly InMemoryRequestInvoker _unavailable = new(null, statusCode: 503);

		public ResponseFactory ResponseFactory => _ok.ResponseFactory;

		private IRequestInvoker Pick(Endpoint e) => e.Node.Uri.Port == 9200 || e.Path.PathAndQuery.Contains("_nodes") ? _unavailable : _ok;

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

	private static DistributedTransport Transport(bool ping) =>
		new(new TransportConfiguration(
			new SniffingNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false),
			new FirstNodeDownAndSniffsFail(),
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{ SniffsOnStartup = false, SniffsOnConnectionFault = true, DisablePings = !ping, ThrowExceptions = false, });

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task AFailedSniffAfterAFailedNodeDoesNotStopTheRequestAsync(bool ping)
	{
		var response = await Transport(ping).GetAsync<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = response.ApiCallDetails.Uri!.Port.Should().Be(9201);
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public void AFailedSniffAfterAFailedNodeDoesNotStopTheRequestSync(bool ping)
	{
		var response = Transport(ping).Get<VoidResponse>("/");

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(response.ApiCallDetails.DebugInformation);
		_ = response.ApiCallDetails.Uri!.Port.Should().Be(9201);
	}
}

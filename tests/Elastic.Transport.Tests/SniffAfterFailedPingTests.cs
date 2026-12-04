// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>
/// A node that failed its ping leaves rotation the way a node that failed its call does: marked dead first, and then the topology is looked at
/// (when sniffing on a connection failure is on). The sniff must not be the next thing asked of the node that has just failed.
/// </summary>
public class SniffAfterFailedPingTests
{
	private static readonly int[] Ports = [9200, 9201];

	private sealed class Recording(Func<int, string, int> status) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _plain = new();

		public List<string> Calls { get; } = [];

		public ResponseFactory ResponseFactory => _plain.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData)
			where TResponse : TransportResponse, new() => Respond<TResponse>(endpoint, boundConfiguration, postData);

		public Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new() => Task.FromResult(Respond<TResponse>(endpoint, boundConfiguration, postData));

		private TResponse Respond<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData) where TResponse : TransportResponse, new()
		{
			var port = endpoint.Node.Uri.Port;
			var kind = endpoint.PathAndQuery.Contains("_nodes") ? "sniff" : endpoint.Method == HttpMethod.HEAD ? "ping" : "call";
			Calls.Add($"{kind}@{port}");
			var code = status(port, kind);
			var body = kind == "sniff"
				? "{\"cluster_name\":\"c\",\"nodes\":{" + string.Join(
					",",
					Ports.Select(
						p => $"\"n{p}\":{{\"name\":\"n{p}\",\"roles\":[\"master\",\"data\"],\"http\":{{\"publish_address\":\"127.0.0.1:{p}\"}},\"settings\":{{}}}}"
					)
				) + "}}"
				: "{}";
			using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
			return _plain.ResponseFactory.Create<TResponse>(
				endpoint,
				bound,
				postData,
				code < 0 ? new HttpRequestException("connection refused") : null,
				code < 0 ? null : code,
				new Dictionary<string, IEnumerable<string>> { ["X-Elastic-Product"] = ["Elasticsearch"] },
				stream,
				"application/json",
				body.Length,
				null,
				null
			);
		}

		public void Dispose() { }
	}

	private static (DistributedTransport, Recording, SniffingNodePool) Transport()
	{
		// the first node fails its first ping; every other call is fine (the sniff lists the same two nodes, and a node of a new pool is untested again)
		var pinged = 0;
		var invoker = new Recording((port, kind) => port == 9200 && kind == "ping" && Interlocked.Increment(ref pinged) == 1 ? -1 : 200);
		var pool = new SniffingNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, invoker, productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
			{
				SniffsOnStartup = false,
				SniffsOnConnectionFault = true,
				ThrowExceptions = false
			}
		);
		return (transport, invoker, pool);
	}

	private static readonly EndpointPath Path = new(HttpMethod.GET, "/");

	[Test]
	public async Task TheSniffAfterAFailedPingDoesNotAskTheNodeThatFailedAsync()
	{
		var (transport, invoker, _) = Transport();

		var response = await transport.RequestAsync<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = invoker.Calls.Should().StartWith(["ping@9200", "sniff@9201"], "the node that failed its ping is out of rotation before the sniff looks for a node to ask");
	}

	[Test]
	public void TheSniffAfterAFailedPingDoesNotAskTheNodeThatFailedSync()
	{
		var (transport, invoker, _) = Transport();

		var response = transport.Request<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = invoker.Calls.Should().StartWith(["ping@9200", "sniff@9201"]);
	}

	[Test]
	public async Task AFailedPingStillCountsOnceAgainstTheNode()
	{
		// the ping failure marks the node dead once: moving the sniff after it must not mean marking it twice
		var invoker = new Recording((port, kind) => port == 9200 && kind != "sniff" ? -1 : 200);
		var pool = new StaticNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, invoker, productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))) { ThrowExceptions = false }
		);

		_ = await transport.RequestAsync<VoidResponse>(Path, null, null, null);

		var failed = pool.Nodes.Single(n => n.Uri.Port == 9200);
		_ = failed.IsAlive.Should().BeFalse();
		_ = failed.FailedAttempts.Should().Be(1);
	}
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// Requests share a pool, and whatever one of them learns about a node (it is dead, it is back) the others see at once. With one node that
/// never fails, no interleaving of requests, however the other nodes flap and come back, may make a request fail: the healthy node is in
/// every view, and no request may leave it out of rotation.
/// </summary>
public class ConcurrentRequestProperties
{
	private sealed class Flapping(int healthy, int[] failPercent, bool pings) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _plain = new();
		private readonly ThreadLocal<Random> _random = new(() => new Random(Environment.CurrentManagedThreadId * 7919 + Environment.TickCount));
		private int _calls;

		public int Calls => _calls;

		public ResponseFactory ResponseFactory => _plain.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData) where TResponse : TransportResponse, new() =>
			Respond<TResponse>(endpoint, bound, postData);

		public Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new() => Task.FromResult(Respond<TResponse>(endpoint, bound, postData));

		private TResponse Respond<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData) where TResponse : TransportResponse, new()
		{
			_ = Interlocked.Increment(ref _calls);
			var node = endpoint.Node.Uri.Port - 9200;
			var sniff = endpoint.PathAndQuery.Contains("_nodes");
			var down = node != healthy && _random.Value!.Next(100) < failPercent[node];
			var body = sniff
				? "{\"cluster_name\":\"c\",\"nodes\":{" + string.Join(
					",",
					Enumerable.Range(0, failPercent.Length).Select(
						p => $"\"n{p}\":{{\"name\":\"n{p}\",\"roles\":[\"master\",\"data\"],\"http\":{{\"publish_address\":\"127.0.0.1:{9200 + p}\"}},\"settings\":{{}}}}"
					)
				) + "}}"
				: "{}";
			using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
			return _plain.ResponseFactory.Create<TResponse>(
				endpoint,
				bound,
				postData,
				down ? new HttpRequestException("connection refused") : null,
				down ? null : 200,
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

	private sealed record Setup(PoolKind Pool, int Nodes, int Healthy, int[] FailPercent, bool Pings, int Workers)
	{
		public override string ToString() => $"{Pool} nodes={Nodes} healthy={Healthy} fail%=[{string.Join(",", FailPercent)}] pings={Pings} workers={Workers}";
	}

	private static readonly Gen<Setup> Setups = from pool in Gen.Enum<PoolKind>().Where(p => p != PoolKind.Single)
												from nodes in Gen.Int[2, 5]
												from healthy in Gen.Int[0, nodes - 1]
												from fail in Gen.Int[0, 100].Array[nodes]
												from pings in Gen.Bool
												from workers in Gen.Int[2, 8]
												select new Setup(pool, nodes, healthy, fail, pings, workers);

	private static NodePool PoolOf(Setup s)
	{
		var uris = Enumerable.Range(0, s.Nodes).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")).ToArray();
		return s.Pool switch
		{
			PoolKind.Static => new StaticNodePool(uris, randomize: false),
			PoolKind.Sticky => new StickyNodePool(uris),
			PoolKind.Sniffing => new SniffingNodePool(uris, randomize: false),
			_ => new StickySniffingNodePool(uris)
		};
	}

	private static void NoInterleavingFailsARequest(Setup s, bool isAsync)
	{
		var invoker = new Flapping(s.Healthy, s.FailPercent, s.Pings);
		var pool = PoolOf(s);
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, invoker, productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
			{
				DisablePings = !s.Pings,
				// nodes come back quickly, so that the run goes through the whole life of a node: failing, out of rotation, resurrected
				DeadTimeout = TimeSpan.FromMilliseconds(2),
				MaxDeadTimeout = TimeSpan.FromMilliseconds(5),
				// a sniff that reseeds restarts the walk from fresh nodes, which is the cluster's own answer and not what is tested here
				SniffsOnStartup = false,
				SniffsOnConnectionFault = false,
				SniffInformationLifeSpan = null,
				ThrowExceptions = false
			}
		);

		var failures = new List<string>();
		var path = new EndpointPath(HttpMethod.GET, "/");
		var workers = Enumerable.Range(0, s.Workers).Select(
			_ => Task.Run(
				async () =>
				{
					for (var i = 0; i < 150; i++)
					{
						var response = isAsync
							? await transport.RequestAsync<VoidResponse>(path, null, null, null)
							: transport.Request<VoidResponse>(path, null, null, null);
						if (!response.ApiCallDetails.HasSuccessfulStatusCode)
						{
							lock (failures)
								failures.Add(response.ApiCallDetails.DebugInformation);
						}
					}
				}
			)
		).ToArray();
		Task.WaitAll(workers);

		_ = failures.Should().BeEmpty($"{s}: a request failed although node {s.Healthy} never does\n{failures.FirstOrDefault()}");
		_ = pool.Nodes.Single(n => n.Uri.Port == 9200 + s.Healthy).IsAlive.Should().BeTrue($"{s}: the healthy node was left out of rotation");
	}

	[Test]
	public void ARequestNeverFailsWhileOneNodeIsHealthyAsync() => Setups.Sample(s => NoInterleavingFailsARequest(s, isAsync: true), iter: 60);

	[Test]
	public void ARequestNeverFailsWhileOneNodeIsHealthySync() => Setups.Sample(s => NoInterleavingFailsARequest(s, isAsync: false), iter: 60);
}

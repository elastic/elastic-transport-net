// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Products.Elasticsearch;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Elastic.Transport.HttpBenchmarks;

/// <summary>
/// A real HTTP server whose nodes are the nodes of a <see cref="VirtualCluster"/>: each request that arrives on the port of a node is
/// replayed into the virtual cluster as a call to that node, and the response it builds is written back. What a node does (answers, fails,
/// how big its body is) is a rule of the cluster, and so is the same as in the tests.
/// </summary>
internal static class VirtualClusterServer
{
	/// <summary>The first port the server listens on (BASEPORT, 19200 by default): node i is on <c>BasePort + i</c>.</summary>
	public static readonly int BasePort = int.Parse(Environment.GetEnvironmentVariable("BASEPORT") ?? "19200");

	// the virtual cluster's nodes are 9200 and up; each listener port stands for one of them
	private const int VirtualBase = 9200;

	/// <summary>
	/// Which node of the cluster this process starts at (NODE_OFFSET, 0 by default). One process can serve all the nodes, or each node can be a
	/// process of its own, started with its own BASEPORT and NODE_OFFSET, so that a node can be killed and started again.
	/// </summary>
	private static readonly int NodeOffset = int.Parse(Environment.GetEnvironmentVariable("NODE_OFFSET") ?? "0");

	/// <summary>How many nodes the whole cluster has (CLUSTER_NODES), for the sniff response. By default the nodes of this process.</summary>
	private static int ClusterNodes(int nodes) => int.Parse(Environment.GetEnvironmentVariable("CLUSTER_NODES") ?? nodes.ToString());

	/// <summary>The port of the first node of the whole cluster (CLUSTER_BASEPORT), for the sniff response.</summary>
	private static int ClusterBasePort => int.Parse(Environment.GetEnvironmentVariable("CLUSTER_BASEPORT") ?? BasePort.ToString());

	private static X509Certificate2 SelfSigned()
	{
		using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
		var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
		var san = new SubjectAlternativeNameBuilder();
		san.AddIpAddress(IPAddress.Loopback);
		san.AddDnsName("localhost");
		request.CertificateExtensions.Add(san.Build());
		using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
		return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
	}

	public static async Task<int> RunAsync()
	{
		var nodes = int.Parse(Environment.GetEnvironmentVariable("NODES") ?? "3");
		var scenario = Environment.GetEnvironmentVariable("SCENARIO") ?? "healthy";
		var body = Body(int.Parse(Environment.GetEnvironmentVariable("BODY") ?? "2000"));
		var delayMs = int.Parse(Environment.GetEnvironmentVariable("DELAY_MS") ?? "0");
		// TRUNCATE=1 turns on a reset half way through a body on the nodes of the chaos scenario. Off by default: a connection that Kestrel
		// aborts after a flushed part of a body can leave the client waiting for the rest for ever (a raw HttpClient too, so it is not the
		// transport), which makes a long run stall. BodyReadFailureTests covers the reset with a raw TCP node.
		var truncate = Environment.GetEnvironmentVariable("TRUNCATE") == "1";
		var tls = Environment.GetEnvironmentVariable("TLS") == "1";
		var requireAuth = Environment.GetEnvironmentVariable("AUTH") == "1";
		var slowMs = int.Parse(Environment.GetEnvironmentVariable("SLOW_MS") ?? "800");
		var big = Body(int.Parse(Environment.GetEnvironmentVariable("BIG_BYTES") ?? "1048576"));
		var clusterNodes = ClusterNodes(nodes);
		var sniffBody = ElasticsearchSniffResponseFactory.Create(
			Enumerable.Range(0, clusterNodes).Select(i => new Node(new Uri($"{(tls ? "https" : "http")}://127.0.0.1:{ClusterBasePort + i}"))),
			"9.0.0",
			"127.0.0.1"
		);

		// "flaky": the second node answers 503 to everything; the others answer with the body
		var cluster = Virtual
			.Elasticsearch
			.Bootstrap(nodes)
			.ClientCalls(r => scenario == "flaky" ? r.OnPort(VirtualBase + 1).FailAlways(503) : r.OnPort(VirtualBase + 100).FailAlways(503))
			.ClientCalls(r => r.SucceedAlways().ReturnByteResponse(body))
			.StaticNodePool()
			.Settings(s => s.DisablePing().DisableAuditTrail());
		var transport = cluster.RequestHandler;

		var builder = WebApplication.CreateSlimBuilder();
		_ = builder.Logging.ClearProviders();
		_ = builder.WebHost.ConfigureKestrel(o =>
		{
			var cert = tls ? SelfSigned() : null;
			for (var i = 0; i < nodes; i++)
			{
				if (cert is null)
					o.Listen(IPAddress.Loopback, BasePort + i);
				else
					o.Listen(IPAddress.Loopback, BasePort + i, listen => listen.UseHttps(cert));
			}

			o.AddServerHeader = false;
		});

		var app = builder.Build();
		var clock = System.Diagnostics.Stopwatch.StartNew();
		long served = 0;
		app.Run(async ctx =>
		{
			var nodeIndex = ctx.Connection.LocalPort - BasePort + NodeOffset;
			if (requireAuth && !ctx.Request.Headers.ContainsKey("Authorization"))
			{
				ctx.Response.StatusCode = 401;
				return;
			}

			var requestPath = ctx.Request.Path.Value ?? "/";
			if (scenario == "chaos" && nodeIndex > 0)
			{
				// node 0 never fails. Each other node is down for 25 s of every 150 s, in turn answering 503 and cutting the connection
				var t = (int)clock.Elapsed.TotalSeconds + nodeIndex * 37;
				if (t % 150 < 25)
				{
					if ((t / 150 + nodeIndex) % 2 == 0)
					{
						ctx.Abort();
						return;
					}

					ctx.Response.StatusCode = 503;
					return;
				}
			}

			// a connection now and then is closed by the server, as a load balancer or a restart would
			if (scenario == "chaos" && Interlocked.Increment(ref served) % 1500 == 0)
				ctx.Response.Headers.Connection = "close";

			// drain the body so the connection can be reused, and say how much of it arrived
			long received = 0;
			if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
			{
				var buffer = new byte[16 * 1024];
				int read;
				// what was sent, not what went over the wire: a compressed body is counted once it is inflated
				Stream input = ctx.Request.Headers.ContentEncoding == "gzip"
					? new System.IO.Compression.GZipStream(ctx.Request.Body, System.IO.Compression.CompressionMode.Decompress)
					: ctx.Request.Body;
				while ((read = await input.ReadAsync(buffer)) > 0)
					received += read;
			}

			if (delayMs > 0)
				await Task.Delay(delayMs);

			ctx.Response.Headers["X-Received-Bytes"] = received.ToString();
			ctx.Response.Headers["X-Elastic-Product"] = "Elasticsearch";

			// what the paths stand for: a sniff, a slow node, a large body, a body that arrives in chunks
			if (requestPath.StartsWith("/_nodes", StringComparison.Ordinal))
			{
				ctx.Response.ContentType = "application/json";
				ctx.Response.ContentLength = sniffBody.Length;
				await ctx.Response.Body.WriteAsync(sniffBody);
				return;
			}

			if (requestPath == "/slow")
				await Task.Delay(slowMs, ctx.RequestAborted).ContinueWith(_ =>
				{ });

			if (requestPath == "/big")
			{
				ctx.Response.ContentType = "application/json";
				ctx.Response.ContentLength = big.Length;
				await ctx.Response.Body.WriteAsync(big);
				return;
			}

			if (requestPath == "/stream")
			{
				// no Content-Length: chunked, a hundred chunks with a pause now and then
				ctx.Response.ContentType = "application/json";
				for (var i = 0; i < 100; i++)
				{
					await ctx.Response.Body.WriteAsync(body.AsMemory(0, 1000));
					if (i % 25 == 24)
						await Task.Delay(2);
				}

				return;
			}

			// on a node that is not the first, now and then the headers and half the body go out and then the connection is reset, as when
			// a node dies while it answers
			if (truncate && scenario == "chaos" && nodeIndex > 0 && Interlocked.Increment(ref served) % 997 == 0)
			{
				ctx.Response.ContentType = "application/json";
				ctx.Response.ContentLength = body.Length;
				await ctx.Response.Body.WriteAsync(body.AsMemory(0, body.Length / 2));
				await ctx.Response.Body.FlushAsync();
				// a reset, as a node that dies sends (Abort alone leaves the peer waiting for the rest of the body)
				if (ctx.Features.Get<Microsoft.AspNetCore.Connections.Features.IConnectionSocketFeature>() is { } socket)
					socket.Socket.LingerState = new LingerOption(true, 0);
				ctx.Abort();
				return;
			}

			// a post says how much of its body arrived, so that a client can see that none of it was lost or doubled
			if (ctx.Request.Method == "POST")
			{
				var ack = Encoding.UTF8.GetBytes($"{{\"took\":3,\"received\":{received},\"errors\":false}}");
				ctx.Response.ContentType = "application/json";
				ctx.Response.ContentLength = ack.Length;
				await ctx.Response.Body.WriteAsync(ack);
				return;
			}

			var node = new Uri($"http://127.0.0.1:{VirtualBase + (ctx.Connection.LocalPort - BasePort)}");
			var path = new EndpointPath(ctx.Request.Method == "POST" ? HttpMethod.POST : HttpMethod.GET, ctx.Request.Path.Value ?? "/");
			var response = await transport.RequestAsync<BytesResponse>(
				path,
				null,
				null,
				new RequestConfiguration { ForceNode = node, ThrowExceptions = false, DisableAuditTrail = true }
			);

			ctx.Response.StatusCode = response.ApiCallDetails.HttpStatusCode ?? 500;
			ctx.Response.ContentType = "application/json";
			if (response.Body is { Length: > 0 } bytes)
			{
				ctx.Response.ContentLength = bytes.Length;
				await ctx.Response.Body.WriteAsync(bytes);
			}
		});

		Console.WriteLine(
			$"serving {nodes} virtual nodes on {BasePort}..{BasePort + nodes - 1} (cluster nodes from {NodeOffset}), scenario {scenario}, body {body.Length} B, delay {delayMs} ms{(tls ? ", TLS" : "")}{(requireAuth ? ", auth" : "")}"
		);
		await app.RunAsync();
		return 0;
	}

	// a search-like response of about `size` bytes
	private static byte[] Body(int size)
	{
		var sb = new StringBuilder("{\"took\":3,\"timed_out\":false,\"hits\":{\"total\":{\"value\":1000,\"relation\":\"eq\"},\"hits\":[");
		var i = 0;
		while (sb.Length < size - 40)
		{
			if (i++ > 0)
				_ = sb.Append(',');
			_ = sb.Append($"{{\"_index\":\"idx\",\"_id\":\"{i}\",\"_score\":1.0,\"_source\":{{\"title\":\"document number {i}\",\"n\":{i}}}}}");
		}

		_ = sb.Append("]}}");
		return Encoding.UTF8.GetBytes(sb.ToString());
	}
}

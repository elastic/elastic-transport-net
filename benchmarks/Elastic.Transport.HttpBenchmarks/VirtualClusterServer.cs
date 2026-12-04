// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Net;
using System.Text;
using Elastic.Transport.VirtualizedCluster;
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

	public static async Task<int> RunAsync()
	{
		var nodes = int.Parse(Environment.GetEnvironmentVariable("NODES") ?? "3");
		var scenario = Environment.GetEnvironmentVariable("SCENARIO") ?? "healthy";
		var body = Body(int.Parse(Environment.GetEnvironmentVariable("BODY") ?? "2000"));
		var delayMs = int.Parse(Environment.GetEnvironmentVariable("DELAY_MS") ?? "0");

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
			for (var i = 0; i < nodes; i++)
				o.Listen(IPAddress.Loopback, BasePort + i);
			o.AddServerHeader = false;
		});

		var app = builder.Build();
		var clock = System.Diagnostics.Stopwatch.StartNew();
		long served = 0;
		app.Run(async ctx =>
		{
			var nodeIndex = ctx.Connection.LocalPort - BasePort;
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

			// drain the body so the connection can be reused
			if (ctx.Request.ContentLength is > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
				await ctx.Request.Body.CopyToAsync(Stream.Null);
			if (delayMs > 0)
				await Task.Delay(delayMs);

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
			ctx.Response.Headers["X-Elastic-Product"] = "Elasticsearch";
			if (response.Body is { Length: > 0 } bytes)
			{
				ctx.Response.ContentLength = bytes.Length;
				await ctx.Response.Body.WriteAsync(bytes);
			}
		});

		Console.WriteLine(
			$"serving {nodes} virtual nodes on {BasePort}..{BasePort + nodes - 1}, scenario {scenario}, body {body.Length} B, delay {delayMs} ms"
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

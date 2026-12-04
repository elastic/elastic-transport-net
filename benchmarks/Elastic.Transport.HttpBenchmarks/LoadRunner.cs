// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Diagnostics;
using System.Net;
using System.Text;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.HttpBenchmarks;

/// <summary>
/// Drives the transport against the server, one case after another, each at several concurrencies, closed loop: every worker sends its next
/// request when the last answered. Raw <see cref="HttpClient"/> cases do the same work without the transport, so the difference between a
/// transport case and its baseline is what the transport costs. Settings come from environment variables (see README.md).
/// </summary>
internal static class LoadRunner
{
	private static readonly bool ResolveProxy = Environment.GetEnvironmentVariable("PROXY") == "1";

	public static async Task<int> RunAsync()
	{
		var nodes = int.Parse(Environment.GetEnvironmentVariable("NODES") ?? "3");
		var seconds = double.Parse(Environment.GetEnvironmentVariable("SECONDS") ?? "5");
		var concurrencies = (Environment.GetEnvironmentVariable("CONC") ?? "1,8,32,128,512").Split(',').Select(int.Parse).ToArray();
		var only = Environment.GetEnvironmentVariable("ONLY");
		var uris = Enumerable.Range(0, nodes).Select(i => new Uri($"http://127.0.0.1:{VirtualClusterServer.BasePort + i}")).ToArray();
		var bulk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"index\":{}}\n{\"title\":\"document\",\"n\":1,\"tags\":[\"a\",\"b\"]}\n", 150)));

		DistributedTransport Transport(bool auditTrail = true, bool compression = true) =>
			new(new TransportConfiguration(
				new StaticNodePool(uris, randomize: false),
				productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
			)
			{
				DisableAuditTrail = !auditTrail,
				EnableHttpCompression = compression,
				ThrowExceptions = false,
				// resolving the system proxy on every request is a large cost on macOS, and the same for the baseline: leave it out unless asked
				DisableAutomaticProxyDetection = !ResolveProxy,
			});

		var cases = new List<(string Label, Func<Func<Task>> Build)>();

		void Case(string label, Func<Func<Task>> build)
		{
			if (only is null || label.Contains(only, StringComparison.Ordinal))
				cases.Add((label, build));
		}

		Case("raw HttpClient GET (baseline)", () => RawGet(uris));
		Case("transport GET VoidResponse", () =>
		{
			var t = Transport();
			return async () => await t.GetAsync<VoidResponse>("/idx/_search");
		});
		Case("transport GET StringResponse", () =>
		{
			var t = Transport();
			return async () => await t.GetAsync<StringResponse>("/idx/_search");
		});
		Case("transport GET JsonResponse", () =>
		{
			var t = Transport();
			return async () => await t.GetAsync<JsonResponse>("/idx/_search");
		});
		Case("transport GET Void, audit trail off", () =>
		{
			var t = Transport(auditTrail: false);
			return async () => await t.GetAsync<VoidResponse>("/idx/_search");
		});
		Case("raw HttpClient POST 10KB (baseline)", () => RawPost(uris, bulk));
		Case("transport POST 10KB bulk, compressed", () =>
		{
			var t = Transport();
			return async () => await t.PostAsync<VoidResponse>("/_bulk", PostData.Bytes(bulk));
		});
		Case("transport POST 10KB bulk, not compressed", () =>
		{
			var t = Transport(compression: false);
			return async () => await t.PostAsync<VoidResponse>("/_bulk", PostData.Bytes(bulk));
		});

		Console.WriteLine($"{Environment.ProcessorCount} logical cores, client and server share the machine; {seconds}s per line; {nodes} nodes");
		Console.WriteLine($"{"case",-42} {"conc",5} {"req/s",9} {"p50 ms",8} {"p99 ms",8} {"B/req",7} {"cpu%",6} {"gc0/1/2",9} {"errors",7}");
		foreach (var (label, build) in cases)
		{
			foreach (var concurrency in concurrencies)
			{
				var operation = build();
				for (var i = 0; i < Math.Min(2000, concurrency * 20); i++) // connections, the JIT and the caches
					await operation();

				var r = await MeasureAsync(concurrency, seconds, operation);
				Console.WriteLine(
					$"{label,-42} {concurrency,5} {r.RequestsPerSecond,9:F0} {r.P50,8:F2} {r.P99,8:F2} {r.BytesPerRequest,7:F0} {r.CpuPercent,6:F0} {r.Gen0 + "/" + r.Gen1 + "/" + r.Gen2,9} {r.Errors,7}"
				);
				if (r.AllocationsByType is { } byType)
				{
					foreach (var (type, bytes) in byType)
						Console.WriteLine($"      {bytes / Math.Max(1, r.Requests),6} B  {type}");
				}
			}
		}

		return 0;
	}

	private static SocketsHttpHandler Handler() =>
		new()
		{
			PooledConnectionLifetime = TimeSpan.FromMinutes(5),
			UseProxy = ResolveProxy,
			AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
		};

	private static Func<Task> RawGet(Uri[] uris)
	{
		var client = new HttpClient(Handler());
		var n = 0;
		return async () =>
		{
			using var response = await client.GetAsync(
				new Uri(uris[Interlocked.Increment(ref n) % uris.Length], "/idx/_search"),
				HttpCompletionOption.ResponseHeadersRead
			);
			await response.Content.CopyToAsync(Stream.Null);
		};
	}

	private static Func<Task> RawPost(Uri[] uris, byte[] body)
	{
		var client = new HttpClient(Handler());
		var n = 0;
		return async () =>
		{
			using var content = new ByteArrayContent(body);
			content.Headers.ContentType = new("application/x-ndjson");
			using var response = await client.PostAsync(new Uri(uris[Interlocked.Increment(ref n) % uris.Length], "/_bulk"), content);
			await response.Content.CopyToAsync(Stream.Null);
		};
	}

	private sealed record Measurement(
		long Requests,
		double RequestsPerSecond,
		double P50,
		double P99,
		double BytesPerRequest,
		double CpuPercent,
		int Gen0,
		int Gen1,
		int Gen2,
		long Errors,
		IReadOnlyList<(string Type, long Bytes)>? AllocationsByType
	);

	private static async Task<Measurement> MeasureAsync(int concurrency, double seconds, Func<Task> operation)
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();
		using var allocations = Environment.GetEnvironmentVariable("ALLOCS") == "1" ? new AllocationSampler() : null;
		var gen0 = GC.CollectionCount(0);
		var gen1 = GC.CollectionCount(1);
		var gen2 = GC.CollectionCount(2);
		var allocated = GC.GetTotalAllocatedBytes(false);
		var cpu = Process.GetCurrentProcess().TotalProcessorTime;
		var clock = Stopwatch.StartNew();
		var latencies = new List<long>[concurrency];
		long errors = 0;

		var workers = Enumerable
			.Range(0, concurrency)
			.Select(w => Task.Run(async () =>
			{
				var mine = latencies[w] = new List<long>(1024);
				while (clock.Elapsed.TotalSeconds < seconds)
				{
					var started = Stopwatch.GetTimestamp();
					try
					{
						await operation();
					}
					catch
					{
						_ = Interlocked.Increment(ref errors);
					}

					mine.Add(Stopwatch.GetTimestamp() - started);
				}
			}))
			.ToArray();
		await Task.WhenAll(workers);

		var elapsed = clock.Elapsed.TotalSeconds;
		var busy = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalSeconds / elapsed / Environment.ProcessorCount * 100;
		var sorted = latencies.SelectMany(x => x).Order().ToArray();

		double Ms(double quantile) =>
			sorted.Length == 0 ? 0 : sorted[(int)Math.Min(sorted.Length - 1, sorted.Length * quantile)] * 1000.0 / Stopwatch.Frequency;

		var bytes = GC.GetTotalAllocatedBytes(false) - allocated;
		if (allocations is not null)
			await Task.Delay(300);

		return new Measurement(
			sorted.Length,
			sorted.Length / elapsed,
			Ms(0.5),
			Ms(0.99),
			bytes / (double)Math.Max(1, sorted.Length),
			busy,
			GC.CollectionCount(0) - gen0,
			GC.CollectionCount(1) - gen1,
			GC.CollectionCount(2) - gen2,
			errors,
			allocations?.Top(20)
		);
	}
}

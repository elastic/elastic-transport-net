// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Text;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.HttpBenchmarks;

/// <summary>
/// A long run with a mix of calls, to see that the transport behaves for continued use: every interval it samples the garbage collector, the
/// thread pool, the process, and the metrics of the runtime, <c>HttpClient</c> and the transport (what a metrics pipeline would see), and writes
/// them to <c>series.csv</c> (one row per interval) and <c>metrics.csv</c> (every instrument). At the end it prints the run in windows, and the
/// slope of what should be flat (working set, heap after a full collection, threads, handles, connections).
/// Settings (environment): MINUTES (30), CONC (64), NODES (3), OUT (directory, default <c>soak-out</c>), INTERVAL (seconds, 10).
/// The workload is closed loop and mixed: JSON, string and void reads, compressed bulk posts, calls that are cancelled part way, and every
/// five minutes twenty seconds with nothing to do. Pair it with <c>SCENARIO=chaos</c> on the server: nodes that fail in turn, with a healthy one
/// always up, so that no call should fail.
/// </summary>
internal static class SoakRunner
{
	public static async Task<int> RunAsync()
	{
		var minutes = double.Parse(Environment.GetEnvironmentVariable("MINUTES") ?? "30", CultureInfo.InvariantCulture);
		var concurrency = int.Parse(Environment.GetEnvironmentVariable("CONC") ?? "64", CultureInfo.InvariantCulture);
		var nodes = int.Parse(Environment.GetEnvironmentVariable("NODES") ?? "3", CultureInfo.InvariantCulture);
		var interval = double.Parse(Environment.GetEnvironmentVariable("INTERVAL") ?? "10", CultureInfo.InvariantCulture);
		// the share of calls (percent) that are cancelled part way
		var cancelShare = int.Parse(Environment.GetEnvironmentVariable("CANCEL") ?? "10", CultureInfo.InvariantCulture);
		var outDir = Environment.GetEnvironmentVariable("OUT") ?? "soak-out";
		_ = Directory.CreateDirectory(outDir);

		var tls = Environment.GetEnvironmentVariable("TLS") == "1";
		var auth = Environment.GetEnvironmentVariable("AUTH") == "1";
		var poolKind = Environment.GetEnvironmentVariable("POOL") ?? "static";
		var scheme = tls ? "https" : "http";
		var uris = Enumerable.Range(0, nodes).Select(i => new Uri($"{scheme}://127.0.0.1:{VirtualClusterServer.BasePort + i}")).ToArray();
		var bulk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"index\":{}}\n{\"title\":\"document\",\"n\":1,\"tags\":[\"a\",\"b\"]}\n", 150)));
		var bigBulk = Encoding.UTF8.GetBytes(
			string.Concat(Enumerable.Repeat("{\"index\":{}}\n{\"title\":\"document\",\"n\":1,\"tags\":[\"a\",\"b\"]}\n", 30_000))
		);
		var chunk = new byte[8192];
		Array.Fill(chunk, (byte)'x');
		const int StreamedChunks = 200;

		using var metrics = new MetricCollector();
		NodePool pool = nodes == 1
			? new SingleNodePool(uris[0])
			: poolKind == "sniffing" ? new SniffingNodePool(uris, randomize: false) : new StaticNodePool(uris, randomize: false);
		var transport = new DistributedTransport(new TransportConfiguration(
			pool,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{
			ThrowExceptions = false,
			EnableHttpCompression = true,
			DisableAutomaticProxyDetection = true,
			// short, so that a call that is stuck is a failure of the run and not a wait of a minute
			RequestTimeout = TimeSpan.FromSeconds(10),
			// a sniffing pool sniffs when its nodes are this old, so a long run sniffs again and again
			SniffInformationLifeSpan = TimeSpan.FromSeconds(20),
			Authentication = auth ? new BasicAuthentication("soak", "soak") : null,
			ServerCertificateValidationCallback = tls ? CertificateValidations.AllowAll : null
		});

		// a per request configuration that is kept and passed again, as an application does with its options
		var shared = new RequestConfiguration { RequestTimeout = TimeSpan.FromSeconds(20), ThrowExceptions = false };

		var clock = Stopwatch.StartNew();
		var latency = new LatencyHistogram();
		long requests = 0, wrong = 0, cancelled = 0, timedOut = 0;
		var failures = new ConcurrentDictionary<string, (long Count, string Sample)>();
		var stop = false;

		bool Idle()
		{
			// the last twenty seconds of every five minutes
			var t = clock.Elapsed.TotalSeconds;
			return t >= 280 && t % 300 >= 280;
		}

		async Task Worker(int id)
		{
			var random = new Random(id * 7919);
			var own = 0L;
			while (!Volatile.Read(ref stop))
			{
				if (Idle())
				{
					await Task.Delay(100);
					continue;
				}

				var started = Stopwatch.GetTimestamp();
				var cancelThis = random.Next(100) < cancelShare;
				// the weights of the calls that are not cancelled
				var kind = random.Next(10_000) < 5 ? 100 : random.Next(100);
				try
				{
					ApiCallDetails details;
					bool ok;
					if (cancelThis)
					{
						// cancelled after a moment: either it is done by then, or it is cancelled, and neither is a failure
						using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(random.Next(0, 4)));
						try
						{
							var r = await transport.GetAsync<StringResponse>("/idx/_search", cts.Token);
							details = r.ApiCallDetails;
							ok = true;
							// whatever the call was doing when it was cancelled (a ping, a sniff, the body) is why it failed, and not a failure
							if (!details.HasSuccessfulStatusCode && cts.IsCancellationRequested)
							{
								_ = Interlocked.Increment(ref cancelled);
								continue;
							}
						}
						catch (OperationCanceledException)
						{
							_ = Interlocked.Increment(ref cancelled);
							continue;
						}
						catch (TransportException e) when (cts.IsCancellationRequested)
						{
							_ = e;
							_ = Interlocked.Increment(ref cancelled);
							continue;
						}
					}
					else if (kind < 30)
					{
						var r = await transport.GetAsync<JsonResponse>("/idx/_search");
						details = r.ApiCallDetails;
						ok = r.Get<int>("hits.total.value") == 1000;
					}
					else if (kind < 40)
					{
						var r = await transport.GetAsync<StringResponse>("/idx/_search");
						details = r.ApiCallDetails;
						ok = r.Body is { Length: > 100 } b && b.StartsWith("{\"took\"", StringComparison.Ordinal);
					}
					else if (kind < 47)
					{
						details = (await transport.GetAsync<VoidResponse>("/idx/_search")).ApiCallDetails;
						ok = true;
					}
					else if (kind < 58)
					{
						// a compressed bulk: the server counts the bytes it inflates
						var r = await transport.PostAsync<JsonResponse>("/_bulk", PostData.Bytes(bulk));
						details = r.ApiCallDetails;
						ok = r.Get<long>("received") == bulk.Length;
					}
					else if (kind < 70)
					{
						// a configuration that is new for every call, as the Elasticsearch client makes for a call with options
						var configuration = new RequestConfiguration
						{
							RequestTimeout = TimeSpan.FromSeconds(30),
							OpaqueId = $"soak-{id}-{own++}",
							ThrowExceptions = false
						};
						var r = await transport.RequestAsync<JsonResponse>(new EndpointPath(HttpMethod.GET, "/idx/_search"), null, null, configuration);
						details = r.ApiCallDetails;
						ok = r.Get<int>("hits.total.value") == 1000;
					}
					else if (kind < 75)
					{
						var r = await transport.RequestAsync<JsonResponse>(new EndpointPath(HttpMethod.GET, "/idx/_search"), null, null, shared);
						details = r.ApiCallDetails;
						ok = r.Get<int>("hits.total.value") == 1000;
					}
					else if (kind < 80)
					{
						// a body that arrives in chunks, with no length, read by the caller
						using var r = await transport.GetAsync<StreamResponse>("/stream");
						details = r.ApiCallDetails;
						var total = 0L;
						var buffer = new byte[4096];
						int read;
						while ((read = await r.Body.ReadAsync(buffer)) > 0)
							total += read;
						ok = total == 100_000;
					}
					else if (kind < 84)
					{
						var r = await transport.GetAsync<BytesResponse>("/big");
						details = r.ApiCallDetails;
						ok = r.Body is { Length: > 1_000_000 };
					}
					else if (kind < 87)
					{
						var r = await transport.PostAsync<JsonResponse>("/_bulk", PostData.Bytes(bigBulk));
						details = r.ApiCallDetails;
						ok = r.Get<long>("received") == bigBulk.Length;
					}
					else if (kind < 90)
					{
						// a body written to the request stream as it is sent, with no length known in advance
						var data = PostData.StreamHandler(chunk, (c, stream) =>
						{
							for (var i = 0; i < StreamedChunks; i++)
								stream.Write(c, 0, c.Length);
						}, async (c, stream, ct) =>
						{
							for (var i = 0; i < StreamedChunks; i++)
								await stream.WriteAsync(c, ct);
						});
						var r = await transport.PostAsync<JsonResponse>("/_bulk", data);
						details = r.ApiCallDetails;
						ok = r.Get<long>("received") == (long)StreamedChunks * chunk.Length;
					}
					else if (kind < 100)
					{
						var lines = Enumerable.Range(0, 40).Select(i => $"{{\"index\":{{\"_id\":\"{i}\"}}}}").ToArray();
						var r = await transport.PostAsync<JsonResponse>("/_bulk", PostData.MultiJson(lines));
						details = r.ApiCallDetails;
						ok = r.Get<long>("received") > 0;
					}
					else
					{
						// a node that is too slow for the call's own timeout: pinned to a node, so that it says nothing against the pool
						var configuration = new RequestConfiguration
						{
							RequestTimeout = TimeSpan.FromMilliseconds(150),
							ForceNode = uris[0],
							ThrowExceptions = false
						};
						var r = await transport.RequestAsync<StringResponse>(new EndpointPath(HttpMethod.GET, "/slow"), null, null, configuration);
						details = r.ApiCallDetails;
						ok = true;
						if (!details.HasSuccessfulStatusCode && IsCancellation(details.OriginalException))
						{
							_ = Interlocked.Increment(ref timedOut);
							continue;
						}
					}

					if (!details.HasSuccessfulStatusCode)
					{
						_ = failures.AddOrUpdate(
							$"{details.HttpStatusCode?.ToString(CultureInfo.InvariantCulture) ?? "none"} {details.OriginalException?.GetType().Name}",
							_ => (1, details.DebugInformation.Replace("\n", " | ")[..Math.Min(700, details.DebugInformation.Length)]),
							(_, old) => (old.Count + 1, old.Sample)
						);
					}
					else if (!ok)
					{
						_ = Interlocked.Increment(ref wrong);
					}
				}
				catch (Exception e)
				{
					_ = failures.AddOrUpdate($"thrown {e.GetType().Name}", _ => (1, e.Message), (_, old) => (old.Count + 1, old.Sample));
				}

				latency.Record(Stopwatch.GetTimestamp() - started);
				_ = Interlocked.Increment(ref requests);
			}
		}

		// warm up: connections, the JIT, the caches
		for (var i = 0; i < 2000; i++)
			_ = await transport.GetAsync<VoidResponse>("/idx/_search");

		Console.WriteLine(
			$"soak: {minutes} min, {concurrency} workers, {nodes} nodes ({poolKind} pool{(tls ? ", TLS" : "")}{(auth ? ", auth" : "")}), sampling every {interval}s, output in {Path.GetFullPath(outDir)}"
		);
		Console.WriteLine(
			$"GC: server={System.Runtime.GCSettings.IsServerGC} latency={System.Runtime.GCSettings.LatencyMode}, {Environment.ProcessorCount} logical cores, {Environment.Version}"
		);

		clock.Restart();
		var workers = Enumerable.Range(0, concurrency).Select(w => Task.Run(() => Worker(w))).ToArray();

		using var process = Process.GetCurrentProcess();
		var samples = new List<Sample>();
		var series = new StringBuilder(Sample.Header + "\n");
		var metricRows = new StringBuilder("t,metric,count,sum,max,last\n");
		var previousRequests = 0L;
		var previousAllocated = GC.GetTotalAllocatedBytes(false);
		var previousPause = GC.GetTotalPauseDuration();
		var previousCpu = process.TotalProcessorTime;
		var previousCompleted = ThreadPool.CompletedWorkItemCount;
		var previousContention = Monitor.LockContentionCount;
		var previousGc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
		var previousT = 0.0;
		var next = interval;

		Console.WriteLine(Sample.Header.Replace(',', ' '));
		while (clock.Elapsed.TotalMinutes < minutes)
		{
			await Task.Delay(TimeSpan.FromSeconds(Math.Max(0.05, next - clock.Elapsed.TotalSeconds)));
			var t = clock.Elapsed.TotalSeconds;
			var dt = t - previousT;
			process.Refresh();

			var done = Interlocked.Read(ref requests);
			var allocated = GC.GetTotalAllocatedBytes(false);
			var pause = GC.GetTotalPauseDuration();
			var cpu = process.TotalProcessorTime;
			var completed = ThreadPool.CompletedWorkItemCount;
			var contention = Monitor.LockContentionCount;
			var gc = (GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
			var info = HeapAfterFullCollection();
			var drained = latency.Drain();
			var snapshot = metrics.Snapshot();

			var n = done - previousRequests;
			var sample = new Sample(
				t,
				n,
				n / dt,
				drained.P50,
				drained.P99,
				drained.P999,
				drained.Max,
				(allocated - previousAllocated) / Math.Max(1.0, n),
				gc.Item1 - previousGc.Item1,
				gc.Item2 - previousGc.Item2,
				gc.Item3 - previousGc.Item3,
				(pause - previousPause).TotalMilliseconds / dt,
				info.Gen2Bytes / 1048576.0,
				info.LohBytes / 1048576.0,
				GC.GetGCMemoryInfo().FragmentedBytes / 1048576.0,
				GC.GetTotalMemory(false) / 1048576.0,
				process.WorkingSet64 / 1048576.0,
				process.PrivateMemorySize64 / 1048576.0,
				process.Threads.Count,
				process.HandleCount,
				ThreadPool.ThreadCount,
				ThreadPool.PendingWorkItemCount,
				(completed - previousCompleted) / dt,
				(cpu - previousCpu).TotalSeconds / dt / Environment.ProcessorCount * 100,
				(contention - previousContention) / dt,
				Interlocked.Read(ref cancelled),
				Interlocked.Read(ref wrong),
				failures.Values.Sum(f => f.Count),
				snapshot.Gauge("http.client.open_connections", "idle"),
				snapshot.Gauge("http.client.open_connections", "active"),
				snapshot.Gauge("elastic.transport.nodes", "alive"),
				snapshot.Gauge("elastic.transport.nodes", "dead"),
				snapshot.Count("elastic.transport.node.dead"),
				snapshot.Count("elastic.transport.cluster.operations"),
				snapshot.Count("elastic.transport.request.duration", "outcome=success"),
				snapshot.CountExcept("elastic.transport.request.duration", "outcome=success"),
				snapshot.Max("elastic.transport.request.attempts"),
				snapshot.Mean("elastic.transport.request.attempts")
			);
			samples.Add(sample);
			_ = series.AppendLine(sample.Csv());
			foreach (var row in snapshot.Rows)
				_ = metricRows.AppendLine(FormattableString.Invariant($"{t:F0},{row}"));
			Console.WriteLine(sample.Line());

			previousRequests = done;
			previousAllocated = allocated;
			previousPause = pause;
			previousCpu = cpu;
			previousCompleted = completed;
			previousContention = contention;
			previousGc = gc;
			previousT = t;
			next += interval;
			if (samples.Count % 6 == 0)
			{
				File.WriteAllText(Path.Combine(outDir, "series.csv"), series.ToString());
				File.WriteAllText(Path.Combine(outDir, "metrics.csv"), metricRows.ToString());
			}
		}

		Volatile.Write(ref stop, true);
		await Task.WhenAll(workers);
		File.WriteAllText(Path.Combine(outDir, "series.csv"), series.ToString());
		File.WriteAllText(Path.Combine(outDir, "metrics.csv"), metricRows.ToString());

		Report(samples, failures, Interlocked.Read(ref wrong), Interlocked.Read(ref cancelled));
		Console.WriteLine($"calls that timed out as intended (a slow node, a short timeout): {Interlocked.Read(ref timedOut):N0}");
		return 0;
	}

	private static bool IsCancellation(Exception? e) => e is OperationCanceledException || e?.InnerException is OperationCanceledException;

	private static (double Gen2Bytes, double LohBytes) HeapAfterFullCollection()
	{
		var full = GC.GetGCMemoryInfo(GCKind.FullBlocking);
		var background = GC.GetGCMemoryInfo(GCKind.Background);
		var latest = background.Index > full.Index ? background : full;
		return latest.GenerationInfo.Length > 3 ? (latest.GenerationInfo[2].SizeAfterBytes, latest.GenerationInfo[3].SizeAfterBytes) : (0, 0);
	}

	private static void Report(List<Sample> samples, ConcurrentDictionary<string, (long Count, string Sample)> failures, long wrong, long cancelled)
	{
		Console.WriteLine();
		Console.WriteLine("== windows of 5 minutes ==");
		Console.WriteLine(
			"window   req/s     p50ms    p99ms   p99.9ms   maxms  B/req  gc0/s gc1/s gc2/s  pause ms/s  gen2MB  lohMB  heapMB  wsMB  threads  handles  conns  cpu%"
		);
		foreach (var w in samples.GroupBy(s => (int)(s.T / 300)))
		{
			var l = w.ToList();

			double Avg(Func<Sample, double> f) => l.Average(f);

			double Max(Func<Sample, double> f) => l.Max(f);

			Console.WriteLine(
				FormattableString.Invariant(
					$"{w.Key * 5,2}-{w.Key * 5 + 5,-3} {Avg(s => s.Rps),7:F0} {Avg(s => s.P50),8:F2} {Avg(s => s.P99),8:F2} {Avg(s => s.P999),9:F2} {Max(s => s.Max),7:F1} {Avg(s => s.BytesPerRequest),6:F0} {Avg(s => s.Gen0 / 10.0),6:F1} {Avg(s => s.Gen1 / 10.0),5:F2} {Avg(s => s.Gen2 / 10.0),5:F2} {Avg(s => s.PauseMsPerSecond),10:F2} {Avg(s => s.Gen2Mb),7:F1} {Avg(s => s.LohMb),6:F1} {Avg(s => s.HeapMb),7:F1} {Avg(s => s.WorkingSetMb),6:F0} {Avg(s => s.Threads),7:F0} {Avg(s => s.Handles),8:F0} {Avg(s => s.ConnectionsIdle + s.ConnectionsActive),6:F0} {Avg(s => s.CpuPercent),5:F0}"
				)
			);
		}

		Console.WriteLine();
		Console.WriteLine("== slope after the first 3 minutes (what should be flat) ==");
		var steady = samples.Where(s => s.T >= 180).ToList();
		if (steady.Count > 3)
		{
			void Slope(string name, Func<Sample, double> f, string unit)
			{
				// the idle intervals are left out of the fit: they are not the same load
				var pts = steady.Where(s => !(s.T % 300 >= 281 && s.T >= 280)).Select(s => (x: s.T / 3600.0, y: f(s))).ToList();
				var mx = pts.Average(p => p.x);
				var my = pts.Average(p => p.y);
				var slope = pts.Sum(p => (p.x - mx) * (p.y - my)) / pts.Sum(p => (p.x - mx) * (p.x - mx));
				Console.WriteLine(
					FormattableString.Invariant(
						$"{name,-28} mean {my,9:F1}  slope {slope,9:F2} {unit}/hour  (first {pts.Take(pts.Count / 4).Average(p => p.y):F1}, last {pts.Skip(pts.Count * 3 / 4).Average(p => p.y):F1})"
					)
				);
			}

			Slope("working set", s => s.WorkingSetMb, "MB");
			Slope("gen2 heap after full GC", s => s.Gen2Mb, "MB");
			Slope("LOH after full GC", s => s.LohMb, "MB");
			Slope("heap (GC.GetTotalMemory)", s => s.HeapMb, "MB");
			Slope("threads", s => s.Threads, "threads");
			Slope("handles", s => s.Handles, "handles");
			Slope("connections (idle+active)", s => s.ConnectionsIdle + s.ConnectionsActive, "connections");
			Slope("p99 latency", s => s.P99, "ms");
			Slope("throughput", s => s.Rps, "req/s");
		}

		Console.WriteLine();
		Console.WriteLine(
			$"== calls: {samples.Sum(s => s.Requests):N0}, cancelled on purpose {cancelled:N0}, wrong body {wrong:N0}, failed {failures.Values.Sum(f => f.Count):N0} =="
		);
		foreach (var (key, (count, sample)) in failures.OrderByDescending(f => f.Value.Count))
			Console.WriteLine($"  {count,8:N0}  {key}: {sample}");
	}

	private sealed record Sample(
		double T,
		long Requests,
		double Rps,
		double P50,
		double P99,
		double P999,
		double Max,
		double BytesPerRequest,
		int Gen0,
		int Gen1,
		int Gen2,
		double PauseMsPerSecond,
		double Gen2Mb,
		double LohMb,
		double FragmentedMb,
		double HeapMb,
		double WorkingSetMb,
		double PrivateMb,
		int Threads,
		int Handles,
		int PoolThreads,
		long PoolQueue,
		double PoolCompletedPerSecond,
		double CpuPercent,
		double LockContentionPerSecond,
		long Cancelled,
		long Wrong,
		long Failed,
		double ConnectionsIdle,
		double ConnectionsActive,
		double NodesAlive,
		double NodesDead,
		double NodeDeadEvents,
		double ClusterOperations,
		double TransportSuccess,
		double TransportNotSuccess,
		double AttemptsMax,
		double AttemptsMean
	)
	{
		public const string Header =
			"t,requests,rps,p50_ms,p99_ms,p999_ms,max_ms,bytes_per_req,gc0,gc1,gc2,gc_pause_ms_per_s,gen2_mb,loh_mb,fragmented_mb,heap_mb,working_set_mb,private_mb,threads,handles,pool_threads,pool_queue,pool_completed_per_s,cpu_pct,lock_contention_per_s,cancelled,wrong,failed,conn_idle,conn_active,nodes_alive,nodes_dead,node_dead_events,cluster_ops,transport_success,transport_not_success,attempts_max,attempts_mean";

		public string Csv() =>
			FormattableString.Invariant(
				$"{T:F0},{Requests},{Rps:F0},{P50:F3},{P99:F3},{P999:F3},{Max:F3},{BytesPerRequest:F0},{Gen0},{Gen1},{Gen2},{PauseMsPerSecond:F2},{Gen2Mb:F1},{LohMb:F1},{FragmentedMb:F1},{HeapMb:F1},{WorkingSetMb:F0},{PrivateMb:F0},{Threads},{Handles},{PoolThreads},{PoolQueue},{PoolCompletedPerSecond:F0},{CpuPercent:F0},{LockContentionPerSecond:F0},{Cancelled},{Wrong},{Failed},{ConnectionsIdle},{ConnectionsActive},{NodesAlive},{NodesDead},{NodeDeadEvents},{ClusterOperations},{TransportSuccess},{TransportNotSuccess},{AttemptsMax},{AttemptsMean:F2}"
			);

		public string Line() =>
			FormattableString.Invariant(
				$"{T,5:F0}s {Rps,8:F0} req/s p50 {P50,6:F2} p99 {P99,7:F2} max {Max,8:F1} ms | {BytesPerRequest,5:F0} B/req gc {Gen0}/{Gen1}/{Gen2} pause {PauseMsPerSecond,5:F1} ms/s gen2 {Gen2Mb,6:F1} MB ws {WorkingSetMb,5:F0} MB thr {Threads,3} hnd {Handles,4} conn {ConnectionsIdle + ConnectionsActive,3} nodes {NodesAlive}/{NodesDead} deadEv {NodeDeadEvents} fail {Failed} wrong {Wrong}"
			);
	}

	/// <summary>A log-scale histogram of latencies, drained every interval.</summary>
	private sealed class LatencyHistogram
	{
		private const int Buckets = 256;
		private readonly long[] _counts = new long[Buckets];
		private long _max;

		public void Record(long ticks)
		{
			var microseconds = ticks * 1_000_000.0 / Stopwatch.Frequency;
			var bucket = microseconds < 1 ? 0 : Math.Min(Buckets - 1, (int)(Math.Log2(microseconds) * 8) + 1);
			_ = Interlocked.Increment(ref _counts[bucket]);
			long seen;
			while (ticks > (seen = Volatile.Read(ref _max)) && Interlocked.CompareExchange(ref _max, ticks, seen) != seen)
			{ }
		}

		public (long Count, double P50, double P99, double P999, double Max) Drain()
		{
			var counts = new long[Buckets];
			for (var i = 0; i < Buckets; i++)
				counts[i] = Interlocked.Exchange(ref _counts[i], 0);
			var max = Interlocked.Exchange(ref _max, 0) * 1000.0 / Stopwatch.Frequency;
			var total = counts.Sum();

			double Quantile(double q)
			{
				if (total == 0)
					return 0;
				var target = total * q;
				long seen = 0;
				for (var i = 0; i < Buckets; i++)
				{
					seen += counts[i];
					if (seen >= target)
						return i == 0 ? 0.001 : Math.Pow(2, i / 8.0) / 1000.0;
				}

				return max;
			}

			return (total, Quantile(0.5), Quantile(0.99), Quantile(0.999), max);
		}
	}

	/// <summary>What a metrics pipeline would see: the meters of the runtime, <c>HttpClient</c>, DNS and the transport, aggregated per interval.</summary>
	private sealed class MetricCollector : IDisposable
	{
		private static readonly HashSet<string> MeterNames = ["Elastic.Transport", "System.Net.Http", "System.Net.NameResolution", "System.Runtime"];
		private readonly MeterListener _listener = new();
		private readonly object _gate = new();
		private readonly Dictionary<string, Aggregate> _aggregates = [];

		public MetricCollector()
		{
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (MeterNames.Contains(instrument.Meter.Name))
					listener.EnableMeasurementEvents(instrument);
			};
			_listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
			_listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Record(i, v, tags));
			_listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
			_listener.Start();
		}

		private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
		{
			var key = instrument.Name;
			if (tags.Length > 0)
			{
				var sb = new StringBuilder(key).Append('{');
				foreach (var tag in tags)
				{
					// the port and the address of the server are the nodes; the rest of the tags are bounded too
					_ = sb.Append(tag.Key).Append('=').Append(Convert.ToString(tag.Value, CultureInfo.InvariantCulture)).Append(',');
				}

				key = sb.Append('}').ToString();
			}

			lock (_gate)
			{
				if (!_aggregates.TryGetValue(key, out var a))
					_aggregates[key] = a = new Aggregate(
						instrument.GetType().Name.StartsWith("Counter", StringComparison.Ordinal) || instrument
							.GetType()
							.Name
							.StartsWith("Histogram", StringComparison.Ordinal)
					);
				a.Count++;
				a.Sum += value;
				a.Max = Math.Max(a.Max, value);
				a.Last = instrument.GetType().Name.StartsWith("UpDownCounter", StringComparison.Ordinal) ? a.Last + value : value;
			}
		}

		public Snapshot Snapshot()
		{
			_listener.RecordObservableInstruments();
			lock (_gate)
			{
				var rows = new List<string>();
				var copy = new Dictionary<string, Aggregate>();
				foreach (var (key, a) in _aggregates)
				{
					copy[key] = a.Clone();
					rows.Add(FormattableString.Invariant($"\"{key}\",{a.Count},{a.Sum:G6},{(a.Count == 0 ? 0 : a.Max):G6},{a.Last:G6}"));
					if (a.Resets)
						a.Reset();
				}

				return new Snapshot(copy, rows);
			}
		}

		public void Dispose() => _listener.Dispose();
	}

	private sealed class Aggregate(bool resets)
	{
		public bool Resets { get; } = resets;
		public long Count;
		public double Sum;
		public double Max = double.MinValue;
		public double Last;

		public Aggregate Clone() => new(Resets) { Count = Count, Sum = Sum, Max = Max, Last = Last };

		public void Reset()
		{
			Count = 0;
			Sum = 0;
			Max = double.MinValue;
		}
	}

	private sealed class Snapshot(Dictionary<string, Aggregate> byKey, List<string> rows)
	{
		public List<string> Rows { get; } = rows;

		private IEnumerable<Aggregate> Match(string name, string? tag) =>
			byKey.Where(
				k => (k.Key == name || k.Key.StartsWith(name + "{", StringComparison.Ordinal)) && (tag is null || k.Key.Contains(tag, StringComparison.Ordinal))
			).Select(k => k.Value);

		public double Gauge(string name, string state) => Match(name, "=" + state + ",").Sum(a => a.Last);

		public double Count(string name, string? tag = null) => Match(name, tag).Sum(a => a.Count);

		public double CountExcept(string name, string tag) =>
			byKey.Where(k => k.Key.StartsWith(name + "{", StringComparison.Ordinal) && !k.Key.Contains(tag, StringComparison.Ordinal)).Sum(
				k => (double)k.Value.Count
			);

		public double Max(string name) => Match(name, null).Select(a => a.Count == 0 ? 0 : a.Max).DefaultIfEmpty(0).Max();

		public double Mean(string name)
		{
			var all = Match(name, null).ToList();
			var count = all.Sum(a => a.Count);
			return count == 0 ? 0 : all.Sum(a => a.Sum) / count;
		}
	}
}

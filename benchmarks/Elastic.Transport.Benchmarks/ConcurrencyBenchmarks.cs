// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;

namespace Elastic.Transport.Benchmarks;

/// <summary>
/// Throughput under concurrency: many requests in flight at once against a loopback server that takes a fixed time to answer, which is
/// what a bulk indexer or a busy service does to the transport. Every other benchmark sends one request at a time, so none of them can
/// see a limit that makes requests wait for a connection. Each operation is <see cref="Concurrent"/> requests; the time per
/// operation is how long the batch takes, so a lower mean means more requests per second.
/// </summary>
public class ConcurrencyBenchmarks : IDisposable
{
	private const int Concurrent = 400;
	private const int ServerLatencyMs = 20;

	private static readonly byte[] Response = Encoding.ASCII.GetBytes(
		"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");

	private readonly CancellationTokenSource _stop = new();
	private TcpListener _listener = null!;
	private ITransport _transport = null!;

	/// <summary>80 was the default limit; <see cref="int.MaxValue"/> is the default now.</summary>
	[Params(80, int.MaxValue)]
	public int ConnectionLimit { get; set; }

	[GlobalSetup]
	public async Task Setup()
	{
		_listener = new TcpListener(IPAddress.Loopback, 0);
		_listener.Start();
		_ = Task.Run(AcceptLoop);
		var uri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
		_transport = new DistributedTransport(new TransportConfiguration(uri) { ConnectionLimit = ConnectionLimit });
		await Batch(); // opens the connections
	}

	[Benchmark]
	public Task Batch() => Task.WhenAll(Enumerable.Range(0, Concurrent).Select(_ => _transport.GetAsync<VoidResponse>("/")));

	private async Task AcceptLoop()
	{
		while (!_stop.IsCancellationRequested)
		{
			try
			{
				var client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
				_ = Task.Run(() => Serve(client));
			}
			catch
			{
				return;
			}
		}
	}

	private async Task Serve(TcpClient client)
	{
		using var _ = client;
		client.NoDelay = true;
		var stream = client.GetStream();
		var buffer = new byte[8192];
		var have = 0;
		try
		{
			while (true)
			{
				int end;
				while ((end = IndexOfHeaderEnd(buffer, have)) < 0)
				{
					var read = await stream.ReadAsync(buffer.AsMemory(have)).ConfigureAwait(false);
					if (read == 0)
						return;
					have += read;
				}

				Buffer.BlockCopy(buffer, end + 4, buffer, 0, have - end - 4);
				have -= end + 4;
				await Task.Delay(ServerLatencyMs).ConfigureAwait(false);
				await stream.WriteAsync(Response).ConfigureAwait(false);
			}
		}
		catch
		{
			// the benchmark ended
		}
	}

	private static int IndexOfHeaderEnd(byte[] buffer, int length)
	{
		for (var i = 0; i + 3 < length; i++)
		{
			if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
				return i;
		}

		return -1;
	}

	[GlobalCleanup]
	public void Cleanup() => Dispose();

	public void Dispose()
	{
		_stop.Cancel();
		_listener.Stop();
		GC.SuppressFinalize(this);
	}
}

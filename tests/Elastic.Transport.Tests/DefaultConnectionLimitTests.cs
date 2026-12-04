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
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// With no limit configured nothing holds requests back for a connection, on any target framework. On .NET Framework an unset
/// <c>ServicePoint.ConnectionLimit</c> is 2 per host, so the default is an explicit value there; this is what proves it, on the Windows run.
/// </summary>
public class DefaultConnectionLimitTests
{
	private const int Requests = 24;

	private static readonly byte[] Response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{}");

	// answers every request after a delay, and keeps the highest number of requests it was holding at once
	private sealed class SlowServer : IDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private readonly CancellationTokenSource _stop = new();
		private int _inFlight;
		private int _peak;

		public SlowServer()
		{
			_listener.Start();
			_ = Task.Run(AcceptLoop);
		}

		public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
		public int Peak => Volatile.Read(ref _peak);

		private async Task AcceptLoop()
		{
			while (!_stop.IsCancellationRequested)
			{
				try
				{
					var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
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
			using var connection = client;
			var stream = client.GetStream();
			var buffer = new byte[8192];
			var have = 0;
			try
			{
				while (true)
				{
					int end;
					while ((end = HeaderEnd(buffer, have)) < 0)
					{
#if NET
						var read = await stream.ReadAsync(buffer.AsMemory(have)).ConfigureAwait(false);
#else
						var read = await stream.ReadAsync(buffer, have, buffer.Length - have).ConfigureAwait(false);
#endif
						if (read == 0)
							return;
						have += read;
					}

					Buffer.BlockCopy(buffer, end + 4, buffer, 0, have - end - 4);
					have -= end + 4;

					var now = Interlocked.Increment(ref _inFlight);
					int seen;
					while (now > (seen = Volatile.Read(ref _peak)) && Interlocked.CompareExchange(ref _peak, now, seen) != seen)
					{ }
					await Task.Delay(400).ConfigureAwait(false);
					_ = Interlocked.Decrement(ref _inFlight);
#if NET
					await stream.WriteAsync(Response).ConfigureAwait(false);
#else
					await stream.WriteAsync(Response, 0, Response.Length).ConfigureAwait(false);
#endif
				}
			}
			catch
			{
				// the test ended
			}
		}

		private static int HeaderEnd(byte[] buffer, int length)
		{
			for (var i = 0; i + 3 < length; i++)
			{
				if (buffer[i] == 13 && buffer[i + 1] == 10 && buffer[i + 2] == 13 && buffer[i + 3] == 10)
					return i;
			}

			return -1;
		}

		public void Dispose()
		{
			_stop.Cancel();
			_listener.Stop();
		}
	}

	[Test]
	public async Task ManyRequestsAreInFlightAtOnceWithTheDefaultConfiguration()
	{
		using var server = new SlowServer();
		using var config = new TransportConfiguration(new Uri($"http://127.0.0.1:{server.Port}")) { RequestTimeout = TimeSpan.FromSeconds(20) };
		var transport = new DistributedTransport(config);

		var responses = await Task.WhenAll(Enumerable.Range(0, Requests).Select(_ => Task.Run(() => transport.GetAsync<VoidResponse>("/"))));

		_ = responses.Should().OnlyContain(r => r.ApiCallDetails.HasSuccessfulStatusCode);
		_ = server
			.Peak
			.Should()
			.BeGreaterThanOrEqualTo(Requests / 2, "a limit of 2 connections per host, as .NET Framework has when none is set, would hold it at 2");
	}

	[Test]
	public async Task AConfiguredLimitStillHoldsRequestsBack()
	{
		using var server = new SlowServer();
		using var config = new TransportConfiguration(new Uri($"http://127.0.0.1:{server.Port}"))
		{
			ConnectionLimit = 3,
			RequestTimeout = TimeSpan.FromSeconds(30)
		};
		var transport = new DistributedTransport(config);

		var responses = await Task.WhenAll(Enumerable.Range(0, 9).Select(_ => Task.Run(() => transport.GetAsync<VoidResponse>("/"))));

		_ = responses.Should().OnlyContain(r => r.ApiCallDetails.HasSuccessfulStatusCode);
		_ = server.Peak.Should().BeLessThanOrEqualTo(3);
	}
}

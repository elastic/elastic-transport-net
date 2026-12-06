// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Elastic.Transport.Extensions.Http.Tests;

public class HttpClientFactoryTests
{
	private const string Json = "{\"hello\":\"world\"}";

	// a node that answers every request on a connection of its own with the same body, gzipped when asked to
	private sealed class Node : IDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private readonly CancellationTokenSource _stop = new();
		public int Requests;
		public string LastRequestHead = "";

		public Node(bool gzip)
		{
			_listener.Start();
			Uri = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
			_ = Task.Run(async () =>
			{
				while (!_stop.IsCancellationRequested)
				{
					try
					{
						var client = await _listener.AcceptTcpClientAsync(_stop.Token);
						_ = Task.Run(() => Serve(client, gzip));
					}
					catch
					{
						return;
					}
				}
			});
		}

		public Uri Uri { get; }

		private async Task Serve(TcpClient client, bool gzip)
		{
			using var connection = client;
			var stream = client.GetStream();
			var head = new StringBuilder();
			var buffer = new byte[1];
			while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
			{
				if (await stream.ReadAsync(buffer.AsMemory(0, 1)) == 0)
					return;
				_ = head.Append((char)buffer[0]);
			}

			_ = Interlocked.Increment(ref Requests);
			LastRequestHead = head.ToString();
			var plain = Encoding.UTF8.GetBytes(Json);
			var body = plain;
			if (gzip)
			{
				using var compressed = new MemoryStream();
				using (var zip = new GZipStream(compressed, CompressionMode.Compress, leaveOpen: true))
					zip.Write(plain, 0, plain.Length);
				body = compressed.ToArray();
			}

			var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n{(gzip ? "Content-Encoding: gzip\r\n" : "")}Connection: close\r\n\r\n";
			var headBytes = Encoding.ASCII.GetBytes(response);
			await stream.WriteAsync(headBytes);
			await stream.WriteAsync(body);
		}

		public void Dispose()
		{
			_stop.Cancel();
			_listener.Stop();
		}
	}

	private sealed class CountingHandler : DelegatingHandler
	{
		public int Seen;

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Seen);
			return base.SendAsync(request, cancellationToken);
		}

#if NET5_0_OR_GREATER
		protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Seen);
			return base.Send(request, cancellationToken);
		}
#endif
	}

	private static ServiceProvider Build(Node node, CountingHandler counting, Func<TransportConfigurationDescriptor, TransportConfigurationDescriptor>? configure = null)
	{
		var services = new ServiceCollection();
		_ = services.AddElasticTransportHttpClient().AddHttpMessageHandler(() => counting);
		_ = services.AddSingleton<ITransportConfiguration>(p =>
		{
			var descriptor = new TransportConfigurationDescriptor(new SingleNodePool(node.Uri), p.CreateElasticHttpRequestInvoker());
			return configure?.Invoke(descriptor) ?? descriptor;
		});
		_ = services.AddSingleton<ITransport>(p => new DistributedTransport(p.GetRequiredService<ITransportConfiguration>()));
		return services.BuildServiceProvider();
	}

	[Test]
	public async Task RequestsGoThroughTheHandlerPipelineOfTheNamedClient()
	{
		using var node = new Node(gzip: false);
		var counting = new CountingHandler();
		using var provider = Build(node, counting);
		var transport = provider.GetRequiredService<ITransport>();

		var first = await transport.GetAsync<StringResponse>("/");
		var second = await transport.GetAsync<StringResponse>("/");
		var sync = transport.Get<StringResponse>("/");

		_ = first.Body.Should().Be(Json);
		_ = second.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = sync.Body.Should().Be(Json);
		_ = counting.Seen.Should().Be(3, "every request, sync and async, passed the handler that was added to the named client");
		_ = node.Requests.Should().Be(3);
	}

	[Test]
	public async Task TheTransportsCompressionSettingReachesThePrimaryHandler()
	{
		using var node = new Node(gzip: true);

		using (var provider = Build(node, new CountingHandler()))
		{
			var response = await provider.GetRequiredService<ITransport>().GetAsync<StringResponse>("/");
			_ = response.Body.Should().Be(Json, "compression is on by default, which turns on response decompression of the primary handler");
		}

		using (var provider = Build(node, new CountingHandler(), d => d.EnableHttpCompression(false)))
		{
			var response = await provider.GetRequiredService<ITransport>().GetAsync<StringResponse>("/");
			_ = response.Body.Should().NotBe(Json, "with compression off the primary handler leaves the gzip body as it came");
		}
	}

	[Test]
	public async Task TheClientNameIsTheOneYouPick()
	{
		using var node = new Node(gzip: false);
		var counting = new CountingHandler();
		var services = new ServiceCollection();
		_ = services.AddElasticTransportHttpClient("orders").AddHttpMessageHandler(() => counting);
		_ = services.AddSingleton<ITransportConfiguration>(p => new TransportConfigurationDescriptor(new SingleNodePool(node.Uri), p.CreateElasticHttpRequestInvoker("orders")));
		using var provider = services.BuildServiceProvider();

		_ = await new DistributedTransport(provider.GetRequiredService<ITransportConfiguration>()).GetAsync<StringResponse>("/");

		_ = counting.Seen.Should().Be(1);
	}

	[Test]
	public void AnEmptyNameIsRefused() =>
		_ = ((Action)(() => new ServiceCollection().AddElasticTransportHttpClient(""))).Should().Throw<ArgumentException>();
}

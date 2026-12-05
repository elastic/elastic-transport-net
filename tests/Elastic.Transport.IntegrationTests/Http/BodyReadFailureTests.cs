// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.IntegrationTests.Http;

/// <summary>
/// A node that answers with its headers and then cannot finish the body (it resets the connection, or stalls and the caller cancels)
/// has failed the request, like a node that cannot be reached: the request fails over to the next node, and with ThrowExceptions off
/// it returns the failure rather than throwing.
/// </summary>
public class BodyReadFailureTests
{
	private enum Behaviour { Whole, ResetsHalfWay, StallsHalfWay }

	// answers every request with a 200 whose headers promise 2000 bytes of body; what follows is the behaviour
	private sealed class RawNode : IDisposable
	{
		private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
		private readonly Behaviour _behaviour;
		private readonly System.Collections.Concurrent.ConcurrentBag<TcpClient> _clients = [];
		private int _requests;

		public RawNode(Behaviour behaviour)
		{
			_behaviour = behaviour;
			_listener.Start();
			_ = Task.Run(AcceptAsync);
		}

		public Uri Uri => new($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
		public int Requests => Volatile.Read(ref _requests);

		private async Task AcceptAsync()
		{
			try
			{
				while (true)
				{
					var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
					// kept, so that a connection that is stalling is not closed by the garbage collector
					_clients.Add(client);
					_ = Task.Run(() => ServeAsync(client));
				}
			}
			catch (ObjectDisposedException) { }
			catch (SocketException) { }
		}

		private async Task ServeAsync(TcpClient client)
		{
			try
			{
				using var stream = client.GetStream();
				var buffer = new byte[8192];
				while (await stream.ReadAsync(buffer).ConfigureAwait(false) > 0)
				{
					_ = Interlocked.Increment(ref _requests);
					var body = new string('x', 2000);
					var head = "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2000\r\n\r\n";
					if (_behaviour == Behaviour.Whole)
					{
						await stream.WriteAsync(Encoding.ASCII.GetBytes(head + body)).ConfigureAwait(false);
						continue;
					}

					await stream.WriteAsync(Encoding.ASCII.GetBytes(head + body[..100])).ConfigureAwait(false);
					if (_behaviour == Behaviour.ResetsHalfWay)
					{
						client.Client.LingerState = new LingerOption(true, 0);
						client.Close();
						return;
					}

					await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
				}
			}
			catch (Exception) { /* the client went away */ }
		}

		public void Dispose()
		{
			_listener.Stop();
			foreach (var client in _clients)
				client.Dispose();
		}
	}

	private static DistributedTransport TransportFor(params RawNode[] nodes) => TransportFor(null, nodes);

	private static DistributedTransport TransportFor(TimeSpan? requestTimeout, params RawNode[] nodes)
	{
		var uris = nodes.Select(n => n.Uri).ToArray();
		NodePool pool = uris.Length == 1 ? new SingleNodePool(uris[0]) : new StaticNodePool(uris, randomize: false);
		return new DistributedTransport(new TransportConfiguration(pool) { ThrowExceptions = false, DisablePings = true, RequestTimeout = requestTimeout, MaxRetryTimeout = TimeSpan.FromSeconds(20) });
	}

	[Test]
	public async Task AConnectionResetHalfWayThroughTheBodyIsAFailedResponse()
	{
		using var node = new RawNode(Behaviour.ResetsHalfWay);
		var transport = TransportFor(node);

		var response = await transport.GetAsync<StringResponse>("/");

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
		response.ApiCallDetails.OriginalException.Should().BeAssignableTo<System.IO.IOException>();
	}

	[Test]
	public async Task TheRequestFailsOverToTheNextNodeWhenTheFirstResetsHalfWayThroughTheBody()
	{
		using var broken = new RawNode(Behaviour.ResetsHalfWay);
		using var healthy = new RawNode(Behaviour.Whole);
		var transport = TransportFor(broken, healthy);

		var response = await transport.GetAsync<StringResponse>("/");

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		response.Body.Should().HaveLength(2000);
		broken.Requests.Should().Be(1);
		healthy.Requests.Should().Be(1);
	}

	[Test]
	public async Task ThrowExceptionsRaisesATransportExceptionAndNotAnUnexpectedOne()
	{
		using var node = new RawNode(Behaviour.ResetsHalfWay);
		var uri = node.Uri;
		var transport = new DistributedTransport(new TransportConfiguration(new SingleNodePool(uri)) { ThrowExceptions = true, DisablePings = true });

		var thrown = await FluentActions.Awaiting(() => transport.GetAsync<StringResponse>("/")).Should().ThrowAsync<TransportException>();

		thrown.And.Should().NotBeOfType<UnexpectedTransportException>();
	}

	[Test]
	public async Task ACallCancelledHalfWayThroughTheBodyReturnsTheFailureAndKeepsTheNodeInRotation()
	{
		using var stalling = new RawNode(Behaviour.StallsHalfWay);
		using var healthy = new RawNode(Behaviour.Whole);
		var transport = TransportFor(stalling, healthy);
		using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

		var response = await transport.GetAsync<StringResponse>("/", cts.Token);

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
		response.ApiCallDetails.OriginalException.Should().BeAssignableTo<OperationCanceledException>();
		// the caller gave up: no other node is tried
		healthy.Requests.Should().Be(0);
		transport.Configuration.NodePool.Nodes.Should().OnlyContain(n => n.IsAlive);
	}

	[Test]
	public async Task ANodeThatStallsHalfWayThroughTheBodyTimesOutLikeOneThatDoesNotAnswer()
	{
		using var stalling = new RawNode(Behaviour.StallsHalfWay);
		var transport = TransportFor(TimeSpan.FromMilliseconds(500), stalling);
		var started = System.Diagnostics.Stopwatch.StartNew();

		var call = transport.GetAsync<StringResponse>("/");
		var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));

		finished.Should().BeSameAs(call, "the request timeout also covers the body: a node that stalls does not keep the call waiting for ever");
		started.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
		var response = await call;
		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
		response.ApiCallDetails.OriginalException.Should().BeAssignableTo<OperationCanceledException>();
	}

	[Test]
	public async Task TheRequestFailsOverFromANodeThatStallsHalfWayThroughTheBody()
	{
		using var stalling = new RawNode(Behaviour.StallsHalfWay);
		using var healthy = new RawNode(Behaviour.Whole);
		var transport = TransportFor(TimeSpan.FromMilliseconds(500), stalling, healthy);

		var call = transport.GetAsync<StringResponse>("/");
		var finished = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));

		finished.Should().BeSameAs(call);
		var response = await call;
		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		response.Body.Should().HaveLength(2000);
		transport.Configuration.NodePool.Nodes.Count(n => !n.IsAlive).Should().Be(1, "the node that stalled is out of rotation");
	}
}

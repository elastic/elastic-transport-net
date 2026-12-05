// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>
/// A caller that gives up (a timeout of its own, a client that disconnected) says nothing about the node it was waiting for: the node must stay in
/// rotation, or every cancelled request takes a healthy node away from all the others.
/// </summary>
public class CancellationNodeHealthTests
{
	/// <summary>Like <c>HttpRequestInvoker</c> when its token is cancelled: the cancellation is the exception of a response, nothing is thrown.</summary>
	internal sealed class CancelledByTheCaller(CancellationTokenSource source, string cancelOn) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _plain = new();

		public ResponseFactory ResponseFactory => _plain.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData)
			where TResponse : TransportResponse, new() => throw new NotSupportedException();

		public Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new()
		{
			var isPing = endpoint.Method == HttpMethod.HEAD;
			if ((isPing && cancelOn == "ping") || (!isPing && cancelOn == "call"))
			{
				source.Cancel();
				using var empty = new MemoryStream();
				return Task.FromResult(
					_plain.ResponseFactory.Create<TResponse>(
						endpoint,
						boundConfiguration,
						postData,
						new TaskCanceledException("the caller cancelled"),
						null,
						new Dictionary<string, IEnumerable<string>>(),
						empty,
						null,
						0,
						null,
						null
					)
				);
			}

			return _plain.RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);
		}

		public void Dispose()
		{ }
	}

	// pings are a thing of the Elasticsearch product: the default product registration never pings, whatever DisablePings says
	private static TransportConfiguration Configure(NodePool pool, CancellationTokenSource source, string cancelOn, bool pings, bool throws) =>
		new(pool, new CancelledByTheCaller(source, cancelOn), productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
		{
			DisablePings = !pings,
			ThrowExceptions = throws,
			// no sniffing: the only HEAD request is the ping
			SniffsOnStartup = false,
			SniffsOnConnectionFault = false
		};

	[Test]
	[Arguments("call", false)]
	[Arguments("ping", true)]
	public async Task ACancelledRequestLeavesEveryNodeInRotationAsync(string cancelOn, bool pings)
	{
		var pool = new StaticNodePool(Enumerable.Range(0, 3).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false);
		using var source = new CancellationTokenSource();
		var transport = new DistributedTransport(
			Configure(pool, source, cancelOn, pings, false)
		);

		_ = await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, source.Token);

		_ = pool.Nodes.Where(n => !n.IsAlive).Select(n => n.Uri.Port).Should().BeEmpty("nothing is wrong with any node: the caller went away");
	}

	[Test]
	[Arguments("call", false, false)]
	[Arguments("call", false, true)]
	[Arguments("ping", true, false)]
	[Arguments("ping", true, true)]
	public async Task ARequestCancelledByItsCallerFailsAsCancelledAsync(string cancelOn, bool pings, bool throws)
	{
		var pool = new StaticNodePool(Enumerable.Range(0, 3).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false);
		using var source = new CancellationTokenSource();
		var transport = new DistributedTransport(
			Configure(pool, source, cancelOn, pings, throws)
		);

		ApiCallDetails details;
		if (throws)
		{
			TransportException? thrown = null;
			try
			{
				_ = await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, source.Token);
			}
			catch (TransportException e)
			{
				thrown = e;
			}

			_ = thrown.Should().NotBeNull();
			_ = thrown!.FailureReason.Should().Be(PipelineFailure.Cancelled);
			details = thrown.ApiCallDetails!;
		}
		else
		{
			var response = await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, source.Token);
			details = response.ApiCallDetails;
		}

		_ = details.IsCancelled.Should().BeTrue();
	}

	[Test]
	public async Task ATimeoutOrAnyEndThatIsNotTheCallersTokenIsNotCancelledAsync()
	{
		// the exception is a cancellation, but the caller's token is never cancelled: a timeout looks like this, and is not the caller's doing
		var pool = new StaticNodePool(new[] { new Uri("http://127.0.0.1:9200") });
		using var neverCancelled = new CancellationTokenSource();
		using var source = new CancellationTokenSource();
		var transport = new DistributedTransport(
			Configure(pool, source, "call", false, false)
		);

		var response = await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, neverCancelled.Token);

		_ = response.ApiCallDetails.IsCancelled.Should().BeFalse();
	}
}

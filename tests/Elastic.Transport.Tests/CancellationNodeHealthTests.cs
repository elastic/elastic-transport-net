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

	[Test]
	[Arguments("call", false)]
	[Arguments("ping", true)]
	public async Task ACancelledRequestLeavesEveryNodeInRotationAsync(string cancelOn, bool pings)
	{
		var pool = new StaticNodePool(Enumerable.Range(0, 3).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false);
		using var source = new CancellationTokenSource();
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, new CancelledByTheCaller(source, cancelOn)) { DisablePings = !pings, ThrowExceptions = false }
		);

		_ = await transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, source.Token);

		_ = pool.Nodes.Where(n => !n.IsAlive).Select(n => n.Uri.Port).Should().BeEmpty("nothing is wrong with any node: the caller went away");
	}
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>A stream response holds its node's connection until it is disposed: a node that failed over must not keep it.</summary>
public class FailedAttemptDisposalTests
{
	private sealed class Recording(IRequestInvoker failing, IRequestInvoker working) : IRequestInvoker
	{
		public List<StreamResponse> Responses { get; } = [];

		public ResponseFactory ResponseFactory => working.ResponseFactory;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new() =>
			Record((endpoint.Node.Uri.Port == 9200 ? failing : working).Request<TResponse>(endpoint, boundConfiguration, postData));

		public async Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new() =>
			Record(
				await (endpoint.Node.Uri.Port == 9200 ? failing : working).RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken)
			);

		private TResponse Record<TResponse>(TResponse response) where TResponse : TransportResponse
		{
			if (response is StreamResponse s)
				Responses.Add(s);
			return response;
		}

		public void Dispose()
		{ }
	}

	private static (DistributedTransport, Recording) Transport()
	{
		var invoker = new Recording(new InMemoryRequestInvoker([1, 2, 3], statusCode: 503), new InMemoryRequestInvoker([4, 5, 6]));
		var pool = new StaticNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		return (new DistributedTransport(new TransportConfiguration(pool, invoker) { DisablePings = true }), invoker);
	}

	[Test]
	public async Task TheStreamOfANodeThatFailedOverIsDisposedAsync()
	{
		var (transport, invoker) = Transport();

		using var response = await transport.RequestAsync<StreamResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = invoker.Responses.Should().HaveCount(2);
		_ = invoker.Responses[0].Body.CanRead.Should().BeFalse("the first node's response was replaced by the second's");
		_ = invoker.Responses[1].Body.CanRead.Should().BeTrue("the answer the caller got is still theirs to read");
	}

	[Test]
	public void TheStreamOfANodeThatFailedOverIsDisposedSync()
	{
		var (transport, invoker) = Transport();

		using var response = transport.Request<StreamResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null);

		_ = invoker.Responses.Should().HaveCount(2);
		_ = invoker.Responses[0].Body.CanRead.Should().BeFalse();
		_ = invoker.Responses[1].Body.CanRead.Should().BeTrue();
	}
}

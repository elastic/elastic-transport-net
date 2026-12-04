// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>A request's attempt is reused by the next request on the thread, so nothing it held may leak into that request or out of the last one.</summary>
public class RequestAttemptReuseTests
{
	// 9200 fails its ping (a failure the request records), and 9201 passes its ping and then throws something that is not a pipeline failure:
	// the request ends with an UnexpectedTransportException that carries the ping failure it saw on the first node
	private sealed class FirstPingFailsThenSecondBreaks : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _unavailable = new(null, statusCode: 503);
		private readonly InMemoryRequestInvoker _ok = new();
		public bool Break { get; set; } = true;

		public ResponseFactory ResponseFactory => _ok.ResponseFactory;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new()
		{
			var ping = endpoint.Method == HttpMethod.HEAD;
			if (endpoint.Node.Uri.Port == 9200)
				return ping
					? _unavailable.Request<TResponse>(endpoint, boundConfiguration, postData)
					: _ok.Request<TResponse>(endpoint, boundConfiguration, postData);
			return !ping && Break
				? throw new InvalidOperationException("the second node broke")
				: _ok.Request<TResponse>(endpoint, boundConfiguration, postData);
		}

		public Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new() => Task.FromResult(Request<TResponse>(endpoint, boundConfiguration, postData));

		public void Dispose()
		{ }
	}

	private static (DistributedTransport, FirstPingFailsThenSecondBreaks) Transport()
	{
		var invoker = new FirstPingFailsThenSecondBreaks();
		var pool = new StaticNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		return (new DistributedTransport(
			new TransportConfiguration(
				pool,
				invoker,
				productRegistration: new Elastic.Transport.Products.Elasticsearch.ElasticsearchProductRegistration(
					typeof(Elastic.Transport.Products.Elasticsearch.ElasticsearchProductRegistration)
				)
			)
		), invoker);
	}

	private static TException Catch<TException>(Action action) where TException : Exception
	{
		try
		{
			action();
		}
		catch (TException e)
		{
			return e;
		}

		throw new InvalidOperationException("nothing was thrown");
	}

	[Test]
	public void AnExceptionKeepsTheFailuresItsRequestSawWhateverRunsNextOnTheThread()
	{
		var (transport, invoker) = Transport();
		var path = new EndpointPath(HttpMethod.GET, "/");

		var first = Catch<UnexpectedTransportException>(() => transport.Request<VoidResponse>(path, null, null, null));
		var seen = first.SeenExceptions.ToList();

		// more requests on this thread, which reuse the attempt: one that fails the same way, one that succeeds, one that is single-node
		_ = Catch<UnexpectedTransportException>(() => transport.Request<VoidResponse>(path, null, null, null));
		invoker.Break = false;
		_ = transport.Request<VoidResponse>(path, null, null, null);

		_ = first.SeenExceptions.Should().HaveCount(1, "the ping failure on the first node, and nothing from later requests");
		_ = first.SeenExceptions.Should().Equal(seen);
	}

	[Test]
	public void ARequestStartsWithNothingTheLastOneLeft()
	{
		var (transport, invoker) = Transport();
		var path = new EndpointPath(HttpMethod.GET, "/");
		invoker.Break = false;

		// fails its first ping, so fails over to the second node: two attempts
		var failedOver = transport.Request<VoidResponse>(path, null, null, null);
		// a request on a pool whose first node is healthy: one attempt, from the same thread, reusing the attempt the last one returned
		var healthy = new DistributedTransport(
			new TransportConfiguration(
				new StaticNodePool([new Uri("http://127.0.0.1:9201"), new Uri("http://127.0.0.1:9200")], randomize: false),
				invoker,
				productRegistration: new Elastic.Transport.Products.Elasticsearch.ElasticsearchProductRegistration(
					typeof(Elastic.Transport.Products.Elasticsearch.ElasticsearchProductRegistration)
				)
			)
		);
		var immediate = healthy.Request<VoidResponse>(path, null, null, null);

		_ = failedOver.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = immediate.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = immediate.ApiCallDetails.AuditTrail!.Count(a => a.Event == Diagnostics.Auditing.AuditEvent.HealthyResponse).Should().Be(1);
		_ = immediate.ApiCallDetails.AuditTrail!
			.Any(a => a.Event is Diagnostics.Auditing.AuditEvent.PingFailure or Diagnostics.Auditing.AuditEvent.BadResponse)
			.Should()
			.BeFalse("nothing of the request before it");
	}
}

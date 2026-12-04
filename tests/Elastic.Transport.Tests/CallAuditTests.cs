// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Diagnostics.Auditing;

namespace Elastic.Transport.Tests;

/// <summary>What the audit trail says about the call to a node, whichever way (sync or async, one node or several) it was made.</summary>
public class CallAuditTests
{
	private sealed class Throwing : IRequestInvoker
	{
		public ResponseFactory ResponseFactory => new InMemoryRequestInvoker().ResponseFactory;

		public TResponse Request<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData
		) where TResponse : TransportResponse, new() => throw new InvalidOperationException("the invoker threw");

		public Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new() => throw new InvalidOperationException("the invoker threw");

		public void Dispose()
		{ }
	}

	private static DistributedTransport Transport(IRequestInvoker invoker, int nodes)
	{
		var uris = Enumerable.Range(0, nodes).Select(i => new Uri($"http://127.0.0.1:{9200 + i}"));
		return new DistributedTransport(new TransportConfiguration(new StaticNodePool(uris, randomize: false), invoker) { DisablePings = true });
	}

	private static readonly EndpointPath Path = new(HttpMethod.GET, "/");

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task AnInvokerThatThrowsIsAuditedAsABadRequestAsync(int nodes)
	{
		var exception = await FluentActions
			.Awaiting(() => Transport(new Throwing(), nodes).RequestAsync<VoidResponse>(Path, null, null, null))
			.Should()
			.ThrowAsync<UnexpectedTransportException>();

		var audit = exception.Which.AuditTrail!.Single();
		_ = audit.Event.Should().Be(AuditEvent.BadRequest);
		_ = audit.Exception.Should().BeOfType<InvalidOperationException>();
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public void AnInvokerThatThrowsIsAuditedAsABadRequestSync(int nodes)
	{
		var exception = FluentActions
			.Invoking(() => Transport(new Throwing(), nodes).Request<VoidResponse>(Path, null, null, null))
			.Should()
			.Throw<UnexpectedTransportException>();

		var audit = exception.Which.AuditTrail!.Single();
		_ = audit.Event.Should().Be(AuditEvent.BadRequest);
		_ = audit.Exception.Should().BeOfType<InvalidOperationException>();
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task ABadResponseIsAuditedAsABadResponseAsync(int nodes)
	{
		var response = await Transport(new InMemoryRequestInvoker([1], statusCode: 503), nodes).RequestAsync<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.AuditTrail!
			.Select(a => a.Event)
			.Should()
			.OnlyContain(
				e => e == AuditEvent.BadResponse || e == AuditEvent.MaxRetriesReached || e == AuditEvent.NoNodesAttempted || e == AuditEvent.FailedOverAllNodes
			);
		_ = response.ApiCallDetails.AuditTrail!.Select(a => a.Event).Should().Contain(AuditEvent.BadResponse);
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task AGoodResponseIsAuditedAsHealthyAsync(int nodes)
	{
		var response = await Transport(new InMemoryRequestInvoker([1]), nodes).RequestAsync<VoidResponse>(Path, null, null, null);

		_ = response.ApiCallDetails.AuditTrail!.Single().Event.Should().Be(AuditEvent.HealthyResponse);
	}

	[Test]
	[Arguments(1)]
	[Arguments(3)]
	public async Task RefusedCredentialsAreAuditedAsABadResponseNotABadRequestAsync(int nodes)
	{
		var transport = new DistributedTransport(new TransportConfiguration(
			new StaticNodePool(Enumerable.Range(0, nodes).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false),
			new InMemoryRequestInvoker(null, statusCode: 401)
		) { DisablePings = true, ThrowExceptions = false });

		var response = await transport.RequestAsync<VoidResponse>(Path, null, null, null);

		var events = response.ApiCallDetails.AuditTrail!.Select(a => a.Event).ToArray();
		_ = events.Should().Contain(AuditEvent.BadResponse, "the node answered");
		_ = events.Should().NotContain(AuditEvent.BadRequest, "there was an answer: nothing failed to be sent");
	}
}

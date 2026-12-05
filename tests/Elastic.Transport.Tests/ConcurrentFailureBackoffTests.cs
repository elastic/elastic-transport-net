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

/// <summary>
/// Requests that are under way on a node when it fails all fail, and each says the same thing. They are one outage, and so one failed attempt:
/// the back-off doubles every two attempts and stops at 30 minutes, so counting each of them keeps a node that was down for seconds out for
/// half an hour.
/// </summary>
public class ConcurrentFailureBackoffTests
{
	// every call to the first node waits until `expected` calls are in flight, and then they fail together
	private sealed class FailsTogether(int expected) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _down = new(null, statusCode: 503);
		private readonly InMemoryRequestInvoker _up = new();
		private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _arrived;

		public ResponseFactory ResponseFactory => _up.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData)
			where TResponse : TransportResponse, new() => throw new NotSupportedException();

		public async Task<TResponse> RequestAsync<TResponse>(
			Endpoint endpoint,
			BoundConfiguration boundConfiguration,
			PostData? postData,
			CancellationToken cancellationToken
		) where TResponse : TransportResponse, new()
		{
			if (endpoint.Node.Uri.Port != 9200)
				return await _up.RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);

			if (Interlocked.Increment(ref _arrived) == expected)
				_ = _gate.TrySetResult(true);
			// the rest of the requests may not have reached this node first: do not wait for them for ever
			_ = await Task.WhenAny(_gate.Task, Task.Delay(TimeSpan.FromSeconds(2), cancellationToken));
			return await _down.RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);
		}

		public void Dispose()
		{ }
	}

	[Test]
	public async Task RequestsThatFailTogetherOnANodeAreOneFailedAttempt()
	{
		const int Concurrent = 32;
		var pool = new StaticNodePool([new Uri("http://127.0.0.1:9200"), new Uri("http://127.0.0.1:9201")], randomize: false);
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, new FailsTogether(Concurrent / 2)) { DisablePings = true, ThrowExceptions = false, DisableAuditTrail = true }
		);
		var started = DateTimeOffset.UtcNow;

		// the pool offers the first node to a request each time round, so make them all start on it
		var calls = Enumerable.Range(0, Concurrent)
			.Select(_ => Task.Run(() => transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, new RequestConfiguration { ForceNode = null })))
			.ToArray();
		var responses = await Task.WhenAll(calls);

		responses.Should().OnlyContain(r => r.ApiCallDetails.HasSuccessfulStatusCode, "every request is answered by the second node");
		var first = pool.Nodes.First(n => n.Uri.Port == 9200);
		first.IsAlive.Should().BeFalse();
		first.FailedAttempts.Should().Be(1);
		(first.DeadUntil - started).Should().BeLessThan(TimeSpan.FromMinutes(3));
	}

	[Test]
	public void ANodeThatFailsAfterItWasTriedAgainGoesOneAttemptFurther()
	{
		var node = new Node(new Uri("http://127.0.0.1:9200"));
		var until = DateTimeOffset.UtcNow.AddMinutes(1);

		for (var i = 0; i < 50; i++)
			_ = node.MarkDeadUnlessDead(until);
		node.FailedAttempts.Should().Be(1);

		node.Resurrect();
		node.MarkDeadUnlessDead(until).Should().BeTrue();
		node.FailedAttempts.Should().Be(2);

		node.MarkAlive();
		node.MarkDeadUnlessDead(until).Should().BeTrue();
		node.FailedAttempts.Should().Be(1);
	}
}

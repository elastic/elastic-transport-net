// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;
using Elastic.Transport.VirtualizedCluster.Providers;

namespace Elastic.Transport.Tests;

/// <summary>
/// The reason a failed request reports is why it stopped. An answer that no other node would change (a 400 or a 500, bad credentials) is
/// the reason when it is what ended the request: not the time, and not the retries, however many nodes were tried before it or however long
/// the call took.
/// </summary>
public class TerminalFailureReasonTests
{
	private sealed class Scripted(Func<int, int> status, TestableDateTimeProvider? clock = null, double secondsPerCall = 0, int[]? sniffs = null) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _plain = new();

		public ResponseFactory ResponseFactory => _plain.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData)
			where TResponse : TransportResponse, new() => Respond<TResponse>(endpoint, boundConfiguration, postData);

		public Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration boundConfiguration, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new() => Task.FromResult(Respond<TResponse>(endpoint, boundConfiguration, postData));

		private TResponse Respond<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData) where TResponse : TransportResponse, new()
		{
			clock?.ChangeTime(t => t.AddSeconds(secondsPerCall));
			var sniff = endpoint.PathAndQuery.Contains("_nodes");
			var code = sniff ? 200 : status(endpoint.Node.Uri.Port);
			var body = sniff && sniffs is not null
				? "{\"cluster_name\":\"c\",\"nodes\":{" + string.Join(
					",",
					sniffs.Select(
						p => $"\"n{p}\":{{\"name\":\"n{p}\",\"roles\":[\"master\",\"data\"],\"http\":{{\"publish_address\":\"127.0.0.1:{p}\"}},\"settings\":{{}}}}"
					)
				) + "}}"
				: "{}";
			using var stream = new System.IO.MemoryStream(System.Text.Encoding.UTF8.GetBytes(body));
			return _plain.ResponseFactory.Create<TResponse>(
				endpoint,
				bound,
				postData,
				code < 0 ? new HttpRequestException("connection refused") : null,
				code < 0 ? null : code,
				new Dictionary<string, IEnumerable<string>> { ["X-Elastic-Product"] = ["Elasticsearch"] },
				stream,
				"application/json",
				body.Length,
				null,
				null
			);
		}

		public void Dispose() { }
	}

	private static readonly int[] Ports = [9200, 9201, 9202];
	private static readonly int[] TwoOfThem = [9200, 9201];

	private static readonly EndpointPath Path = new(HttpMethod.GET, "/");

	private static DistributedTransport Transport(Func<int, int> status, int nodes, int? maxRetries = null, TestableDateTimeProvider? clock = null, double secondsPerCall = 0, double timeoutSeconds = 60)
	{
		var uris = Enumerable.Range(0, nodes).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")).ToArray();
		NodePool pool = nodes == 1 ? new SingleNodePool(uris[0]) : new StaticNodePool(uris, randomize: false);
		if (clock is not null)
			pool.DateTimeProvider = clock;
		return new DistributedTransport(
			new TransportConfiguration(pool, new Scripted(status, clock, secondsPerCall), productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
			{
				DisablePings = true,
				ThrowExceptions = true,
				MaxRetries = maxRetries,
				MaxRetryTimeout = TimeSpan.FromSeconds(timeoutSeconds),
				RequestTimeout = TimeSpan.FromSeconds(timeoutSeconds)
			}
		);
	}

	private static async Task<PipelineFailure?> FailureAsync(DistributedTransport transport)
	{
		var exception = await FluentActions.Awaiting(() => transport.RequestAsync<VoidResponse>(Path, null, null, null)).Should().ThrowAsync<TransportException>();
		return exception.Which.FailureReason;
	}

	private static PipelineFailure? Failure(DistributedTransport transport)
	{
		var exception = FluentActions.Invoking(() => transport.Request<VoidResponse>(Path, null, null, null)).Should().Throw<TransportException>();
		return exception.Which.FailureReason;
	}

	[Test]
	[Arguments(500)]
	[Arguments(400)]
	public async Task AKnownErrorOnTheFirstNodeIsABadResponseNotTheRetriesRunningOut(int code)
	{
		// two nodes: a budget of one retry, of which none was used
		var transport = Transport(_ => code, nodes: 2);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.BadResponse);
	}

	[Test]
	public async Task AKnownErrorAfterNodesThatFailedIsStillABadResponseAsync()
	{
		// the first node is down, the second answers 500: two of the three attempts of a budget of two retries
		var transport = Transport(port => port == 9200 ? -1 : 500, nodes: 3);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.BadResponse);
	}

	[Test]
	public void AKnownErrorAfterNodesThatFailedIsStillABadResponseSync()
	{
		var transport = Transport(port => port == 9200 ? -1 : 500, nodes: 3);

		Failure(transport).Should().Be(PipelineFailure.BadResponse);
	}

	[Test]
	public async Task BadCredentialsAreBadAuthenticationNotTheRetriesRunningOut()
	{
		// two nodes, a budget of one retry: the first node is down, the second does not know us
		var transport = Transport(port => port == 9200 ? -1 : 401, nodes: 2);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.BadAuthentication);
	}

	[Test]
	[Arguments(500)]
	[Arguments(401)]
	public async Task ASlowAnswerThatEndsTheRequestIsNotATimeout(int code)
	{
		// one call takes the whole of the time there is for the request: it is the answer, not the clock, that ended it
		var clock = new TestableDateTimeProvider();
		var transport = Transport(_ => code, nodes: 1, clock: clock, secondsPerCall: 10, timeoutSeconds: 10);

		(await FailureAsync(transport)).Should().Be(code == 401 ? PipelineFailure.BadAuthentication : PipelineFailure.BadResponse);
	}

	[Test]
	public async Task EveryNodeFailingIsTheRetriesRunningOut()
	{
		var transport = Transport(_ => 503, nodes: 3);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.MaxRetriesReached);
	}

	[Test]
	public async Task TheBudgetIsSpentAfterMaxRetriesPlusOneAttempts()
	{
		var transport = Transport(_ => 503, nodes: 5, maxRetries: 1);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.MaxRetriesReached);
	}

	[Test]
	public async Task EveryNodeThereIsFailingIsTheRetriesRunningOutEvenOneAttemptShortOfTheBudget()
	{
		// three nodes, so a budget of two retries; the start-up sniff finds two of them and both fail: there is no node left to try the third attempt on
		var uris = Ports.Select(p => new Uri($"http://127.0.0.1:{p}"));
		var transport = new DistributedTransport(
			new TransportConfiguration(
				new SniffingNodePool(uris, randomize: false),
				new Scripted(_ => 503, sniffs: TwoOfThem),
				productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
			)
			{
				DisablePings = true,
				ThrowExceptions = true,
				SniffsOnStartup = true,
				SniffsOnConnectionFault = false
			}
		);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.MaxRetriesReached);
	}

	[Test]
	public async Task NodesThatFailTooSlowlyAreTheTimeRunningOut()
	{
		var clock = new TestableDateTimeProvider();
		var transport = Transport(_ => 503, nodes: 5, clock: clock, secondsPerCall: 6, timeoutSeconds: 10);

		(await FailureAsync(transport)).Should().Be(PipelineFailure.MaxTimeoutReached);
	}
}

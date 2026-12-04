// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// A request that goes to the next node when one fails sends its body again: every node that is called must get all of it, whichever way
/// the body was made, and whichever way (sync or async, buffered or streamed) it is written.
/// </summary>
public class PostDataRetryProperties
{
	/// <summary>The bodies a caller can make that can be sent more than once.</summary>
	public sealed record Body(string Kind, byte[] Expected, PostData Data)
	{
		public override string ToString() => $"{Kind} ({Expected.Length} bytes)";
	}

	private static readonly Gen<string> Text = Gen.String[0, 200];

	private static readonly Gen<Body> Bodies = Gen.OneOf(
		Gen.Byte.Array[0, 500].Select(b => new Body("Bytes", b, PostData.Bytes(b))),
		Text.Select(t => new Body("String", Encoding.UTF8.GetBytes(t), PostData.String(t))),
		Gen.Byte.Array[0, 500].Select(b => new Body("ReadOnlyMemory", b, PostData.ReadOnlyMemory(b))),
		Text.Select(t => new Body("StreamHandler", Encoding.UTF8.GetBytes(t),
			PostData.StreamHandler(t, (s, stream) => stream.Write(Encoding.UTF8.GetBytes(s)), (s, stream, ct) => stream.WriteAsync(Encoding.UTF8.GetBytes(s), ct).AsTask()))),
		Gen.String[0, 40].Where(l => !l.Contains('\n')).List[0, 6].Select(lines => new Body(
			"MultiJson",
			Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n"))),
			PostData.MultiJson(lines)))
	);

	private sealed class WritingInvoker(int failFirst) : IRequestInvoker
	{
		private readonly InMemoryRequestInvoker _plain = new();
		private int _calls;

		public List<(int Port, byte[] Body)> Sent { get; } = [];

		public ResponseFactory ResponseFactory => _plain.ResponseFactory;

		public TResponse Request<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData) where TResponse : TransportResponse, new()
		{
			var stream = new MemoryStream();
			postData?.Write(stream, bound.ConnectionSettings, bound.DisableDirectStreaming);
			return Respond<TResponse>(endpoint, bound, postData, stream.ToArray());
		}

		public async Task<TResponse> RequestAsync<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData, CancellationToken cancellationToken)
			where TResponse : TransportResponse, new()
		{
			var stream = new MemoryStream();
			if (postData is not null)
				await postData.WriteAsync(stream, bound.ConnectionSettings, bound.DisableDirectStreaming, cancellationToken);
			return Respond<TResponse>(endpoint, bound, postData, stream.ToArray());
		}

		private TResponse Respond<TResponse>(Endpoint endpoint, BoundConfiguration bound, PostData? postData, byte[] written) where TResponse : TransportResponse, new()
		{
			Sent.Add((endpoint.Node.Uri.Port, written));
			var down = Interlocked.Increment(ref _calls) <= failFirst;
			using var stream = new MemoryStream("{}"u8.ToArray());
			return _plain.ResponseFactory.Create<TResponse>(
				endpoint,
				bound,
				postData,
				down ? new HttpRequestException("connection refused") : null,
				down ? null : 200,
				new Dictionary<string, IEnumerable<string>> { ["X-Elastic-Product"] = ["Elasticsearch"] },
				stream,
				"application/json",
				2,
				null,
				null
			);
		}

		public void Dispose() { }
	}

	private static void EveryNodeGetsAllOfIt(Body body, int failFirst, bool isAsync, bool disableDirectStreaming)
	{
		var invoker = new WritingInvoker(failFirst);
		var pool = new StaticNodePool(Enumerable.Range(0, 4).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false);
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, invoker, productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration)))
			{
				DisablePings = true,
				ThrowExceptions = false,
				DisableDirectStreaming = disableDirectStreaming
			}
		);

		var path = new EndpointPath(HttpMethod.POST, "/idx/_bulk");
		var response = isAsync
			? transport.RequestAsync<VoidResponse>(path, body.Data, null, null).GetAwaiter().GetResult()
			: transport.Request<VoidResponse>(path, body.Data, null, null);

		var because = $"{body}, first {failFirst} nodes down, {(isAsync ? "async" : "sync")}, direct streaming {(disableDirectStreaming ? "off" : "on")}";
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue(because);
		_ = invoker.Sent.Should().HaveCount(failFirst + 1, because);
		foreach (var (port, sent) in invoker.Sent)
			_ = sent.Should().Equal(body.Expected, $"the body that node {port} was sent: {because}");
	}

	[Test]
	public void EveryNodeThatIsTriedGetsTheWholeBodyAsync() =>
		Gen.Select(Bodies, Gen.Int[0, 3], Gen.Bool).Sample(t => EveryNodeGetsAllOfIt(t.Item1, t.Item2, isAsync: true, t.Item3), iter: 400);

	[Test]
	public void EveryNodeThatIsTriedGetsTheWholeBodySync() =>
		Gen.Select(Bodies, Gen.Int[0, 3], Gen.Bool).Sample(t => EveryNodeGetsAllOfIt(t.Item1, t.Item2, isAsync: false, t.Item3), iter: 400);
}

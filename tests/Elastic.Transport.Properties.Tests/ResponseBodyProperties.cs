// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Text;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// What a response carries, for every response type, with and without <c>DisableDirectStreaming</c>, whatever the status code:
/// the typed body is what the server sent, and the bytes are kept when the caller asked for them or when the call failed
/// (so an error body can always be read).
/// </summary>
public class ResponseBodyProperties
{
	private enum Kind
	{
		String,
		Bytes,
		Void,
		Json,
		Dynamic
	}

	private static readonly Gen<int> Status = Gen.Frequency(
		(6, Gen.Const(200)),
		(1, Gen.Const(201)),
		(2, Gen.Const(404)),
		(2, Gen.Const(500)),
		(2, Gen.Const(503))
	);

	// a JSON object with a number and a string: {"n":-3,"s":"abc"}
	private static readonly Gen<(int N, string S)> Document = Gen.Select(Gen.Int[-1000, 1000], Gen.Char.AlphaNumeric.Array[0, 12].Select(c => new string(c)));

	private static T Run<T>(byte[] body, int status, bool disableDirectStreaming) where T : TransportResponse, new()
	{
		using var config = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker(body, status))
		{
			DisableDirectStreaming = disableDirectStreaming,
			ThrowExceptions = false,
		};
		return new DistributedTransport(config).Request<T>(new EndpointPath(HttpMethod.GET, "/"), null, null, null);
	}

	[Test]
	public void ATypedResponseHoldsWhatTheServerSentAndBytesAreKeptWhenAskedForOrOnFailure() =>
		Gen.Select(Document, Status, Gen.Bool, Gen.Int[0, 4].Select(i => (Kind)i)).Sample(
			(doc, status, disableDirectStreaming, kind) =>
			{
				var text = $"{{\"n\":{doc.N},\"s\":\"{doc.S}\"}}";
				var body = Encoding.UTF8.GetBytes(text);
				var success = status is >= 200 and < 300;
				var because = $"{kind} status={status} disableDirectStreaming={disableDirectStreaming} body={text}";

				ApiCallDetails details;
				switch (kind)
				{
					case Kind.String:
						var s = Run<StringResponse>(body, status, disableDirectStreaming);
						details = s.ApiCallDetails;
						if (success)
							_ = s.Body.Should().Be(text, because);
						break;
					case Kind.Bytes:
						var b = Run<BytesResponse>(body, status, disableDirectStreaming);
						details = b.ApiCallDetails;
						if (success)
							_ = b.Body.Should().Equal(body, because);
						break;
					case Kind.Json:
						var j = Run<JsonResponse>(body, status, disableDirectStreaming);
						details = j.ApiCallDetails;
						if (success)
						{
							_ = j.Get<int>("n").Should().Be(doc.N, because);
							_ = j.Get<string>("s").Should().Be(doc.S, because);
						}
						break;
					case Kind.Dynamic:
						var d = Run<DynamicResponse>(body, status, disableDirectStreaming);
						details = d.ApiCallDetails;
						if (success)
						{
							_ = d.Get<int>("n").Should().Be(doc.N, because);
							_ = d.Get<string>("s").Should().Be(doc.S, because);
						}
						break;
					default:
						details = Run<VoidResponse>(body, status, disableDirectStreaming).ApiCallDetails;
						break;
				}

				_ = details.HttpStatusCode.Should().Be(status, because);
				_ = details.HasSuccessfulStatusCode.Should().Be(success, because);
				if (disableDirectStreaming || !success)
					_ = details.ResponseBodyInBytes.Should().Equal(body, "the bytes of the response are kept: " + because);
			},
			iter: 3_000
		);
}

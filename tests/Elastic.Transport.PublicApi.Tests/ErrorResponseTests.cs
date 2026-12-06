// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Elastic.Transport;
using Elastic.Transport.Products.Elasticsearch;

#nullable enable

namespace Elastic.Transport.PublicApi.Tests;

/// <summary>
/// This project has no <c>InternalsVisibleTo</c>, so it sees the transport as a client library does: a client can
/// derive its own error from <see cref="ErrorResponse"/> and have the transport fill <c>ApiCallDetails.ProductError</c>.
/// </summary>
public class ErrorResponseTests
{
	private sealed class AcmeError : ErrorResponse
	{
		public string? Code { get; init; }

		public override bool HasError() => Code is not null;
	}

	private sealed class AcmeRegistration() : ElasticsearchProductRegistration(typeof(AcmeRegistration))
	{
		public override bool IsErrorContentType(string? contentType) => true;

		public override ErrorResponse? TryExtractError(BoundConfiguration boundConfiguration, Stream responseStream)
		{
			var code = JsonNode.Parse(responseStream)?["code"]?.GetValue<string>();
			return code is null ? null : new AcmeError { Code = code };
		}
	}

	private static DistributedTransport Transport(int status, string body) =>
		new(new TransportConfigurationDescriptor(
			new SingleNodePool(new Uri("http://localhost:9200")),
			new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(body), status),
			productRegistration: new AcmeRegistration()));

	[Test]
	public async Task ADerivedErrorIsExtractedFromAFailedResponse()
	{
		var response = await Transport(409, """{ "code": "conflict" }""").GetAsync<StringResponse>("/orders/1");

		var error = response.ApiCallDetails.ProductError.Should().BeOfType<AcmeError>().Which;
		_ = error.Code.Should().Be("conflict");
		_ = error.HasError().Should().BeTrue();
	}

	[Test]
	public async Task ABodyWithoutTheErrorLeavesProductErrorNull()
	{
		var response = await Transport(500, """{ "other": 1 }""").GetAsync<StringResponse>("/orders/1");

		_ = response.ApiCallDetails.ProductError.Should().BeNull();
	}
}

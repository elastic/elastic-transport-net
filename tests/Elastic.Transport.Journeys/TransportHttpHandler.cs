// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Net;
using System.Net.Http.Headers;
using Elastic.Transport.Diagnostics.Auditing;

namespace Elastic.Transport.Journeys;

/// <summary>
/// Sends the requests of an <see cref="HttpClient"/> through a <see cref="ITransport"/> and hands the transport's response
/// back as an <see cref="HttpResponseMessage"/>, so a journey exercises the transport (node pool, retries, failover) and not
/// <c>HttpClient</c> directly. What the transport did is added to the response as <see cref="AuditHeader"/>.
/// </summary>
public sealed class TransportHttpHandler(ITransport transport) : HttpMessageHandler
{
	/// <summary>The audit trail of the call as <c>port:Event</c> pairs: which nodes were tried, in order, and what came of each.</summary>
	public const string AuditHeader = "x-transport-audit";

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		var uri = request.RequestUri ?? throw new InvalidOperationException("A journey request needs a URI");
		var method = request.Method.Method.ToUpperInvariant() switch
		{
			"GET" => HttpMethod.GET,
			"POST" => HttpMethod.POST,
			"PUT" => HttpMethod.PUT,
			"DELETE" => HttpMethod.DELETE,
			"HEAD" => HttpMethod.HEAD,
			var other => throw new NotSupportedException($"The transport does not send {other}")
		};

		PostData? body = null;
		string? contentType = null;
		if (request.Content is not null)
		{
			var bytes = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
			if (bytes.Length > 0)
				body = PostData.Bytes(bytes);
			contentType = request.Content.Headers.ContentType?.ToString();
		}

		var configuration = new RequestConfiguration
		{
			ContentType = contentType,
			Accept = request.Headers.Accept.ToString() is { Length: > 0 } accept ? accept : null
		};
		var response = await transport.RequestAsync<BytesResponse>(
			new EndpointPath(method, uri.PathAndQuery),
			body,
			null,
			configuration,
			cancellationToken
		).ConfigureAwait(false);

		var details = response.ApiCallDetails;
		if (details.HttpStatusCode is not { } status)
			throw new HttpRequestException(
				$"The transport got no response: {details.OriginalException?.Message ?? "no node answered"}",
				details.OriginalException
			);

		var message = new HttpResponseMessage((HttpStatusCode)status) { RequestMessage = request };
		if (response.Body is { Length: > 0 } bytesBody)
		{
			message.Content = new ByteArrayContent(bytesBody);
			if (MediaTypeHeaderValue.TryParse(details.ResponseContentType, out var type))
				message.Content.Headers.ContentType = type;
		}
		else
			message.Content = new ByteArrayContent([]);

		if (details.AuditTrail is { Count: > 0 } trail)
			message.Headers.TryAddWithoutValidation(AuditHeader, string.Join(", ", trail.Select(Describe)));
		return message;
	}

	private static string Describe(Audit audit) => audit.Node is { } node ? $"{node.Uri.Port}:{audit.Event}" : audit.Event.ToString();
}

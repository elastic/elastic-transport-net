// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
// The HttpClient request message is not built on .NET Framework, which uses HttpWebRequest.
#if !NETFRAMEWORK
using System;
using System.Collections.Specialized;
using System.Linq;
using System.Net.Http;
using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

/// <summary>The headers of the request message: what is sent, and that nothing is parsed to send it.</summary>
public class RequestMessageHeadersTests
{
	private static HttpRequestMessage Message(TransportConfiguration config)
	{
		using var invoker = new HttpRequestInvoker();
		var endpoint = new Endpoint(new EndpointPath(HttpMethod.GET, "/idx/_search"), new Node(new Uri("http://localhost:9200")));
		return invoker.CreateHttpRequestMessage(endpoint, new BoundConfiguration(config), isAsync: true);
	}

	private static TransportConfiguration Config(NameValueCollection? headers = null) =>
		new(new Uri("http://localhost:9200"), new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))) { Headers = headers };

	[Test]
	public void TheUserAgentIsSentAsTheStringItIs()
	{
		var config = Config();
		var message = Message(config);

		_ = message.Headers.UserAgent.ToString().Should().Be(config.UserAgent!.ToString());
	}

	[Test]
	public void ACallersUserAgentInTheCustomHeadersIsReplacedByOurs()
	{
		var config = Config(new NameValueCollection { { "User-Agent", "mine/1.0" }, { "X-Custom", "a" } });
		var message = Message(config);

		_ = message.Headers.UserAgent.ToString().Should().Be(config.UserAgent!.ToString());
		_ = message.Headers.GetValues("X-Custom").Single().Should().Be("a");
	}

	[Test]
	public void TheOtherHeadersAreThereAndNoConnectionHeaderIsAdded()
	{
		var message = Message(Config());

		_ = message.Headers.Contains("Accept").Should().BeTrue();
		_ = message.Headers.Contains("x-elastic-client-meta").Should().BeTrue();
		_ = message.Headers.Contains("Connection").Should().BeFalse("a new message has none, and one is not made to say there is none");
	}

	private sealed class CapturingHandler : HttpMessageHandler
	{
		public HttpRequestMessage? Request { get; private set; }
		public string[] ContentEncoding { get; private set; } = [];
		public byte[]? Body { get; private set; }

		protected override async System.Threading.Tasks.Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
		{
			Request = request;
			ContentEncoding = [.. request.Content?.Headers.ContentEncoding ?? []];
			Body = request.Content is null ? null : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
			return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
		}
	}

	private static async System.Threading.Tasks.Task<CapturingHandler> Send(bool compression, NameValueCollection headers)
	{
		var handler = new CapturingHandler();
		using var invoker = new HttpRequestInvoker(_ => handler);
		var config = new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://localhost:9200")), invoker).DisablePing().EnableHttpCompression(compression).GlobalHeaders(headers);
		var transport = new DistributedTransport(config);
		_ = await transport.PostAsync<StringResponse>("/x", PostData.Bytes([1, 2, 3]));
		return handler;
	}

	[Test]
	public async System.Threading.Tasks.Task AContentHeaderOfTheCallerGoesOnTheContent()
	{
		// the body is compressed already, and the caller says so
		var handler = await Send(compression: false, new NameValueCollection { { "Content-Encoding", "gzip" }, { "X-Custom", "a" } });

		_ = handler.ContentEncoding.Should().Equal("gzip");
		_ = handler.Request!.Headers.TryGetValues("Content-Encoding", out _).Should().BeFalse();
		_ = handler.Request.Headers.GetValues("X-Custom").Single().Should().Be("a");
		_ = handler.Body.Should().Equal(new byte[] { 1, 2, 3 }, "the body is sent as it is");
	}

	[Test]
	public async System.Threading.Tasks.Task TheCompressionOfTheTransportIsNotSaidTwice()
	{
		var handler = await Send(compression: true, new NameValueCollection { { "Content-Encoding", "gzip" } });

		_ = handler.ContentEncoding.Should().Equal("gzip");
	}
}
#endif

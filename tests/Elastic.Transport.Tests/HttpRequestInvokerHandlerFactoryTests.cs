// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#if !NETFRAMEWORK
using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>The handler factory overload of <see cref="HttpRequestInvoker"/>: the handler it returns is the one that sends, is made once, and goes with the invoker.</summary>
public class HttpRequestInvokerHandlerFactoryTests
{
	private sealed class StubHandler : HttpMessageHandler
	{
		public int Sent;
		public bool Disposed;

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Sent);
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"stub\":true}", System.Text.Encoding.UTF8, "application/json") });
		}

#if NET8_0_OR_GREATER
		protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			_ = Interlocked.Increment(ref Sent);
			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"stub\":true}", System.Text.Encoding.UTF8, "application/json") };
		}
#endif

		protected override void Dispose(bool disposing)
		{
			Disposed = true;
			base.Dispose(disposing);
		}
	}

	[Test]
	public async Task TheHandlerFromTheFactorySendsAndIsMadeOnce()
	{
		var made = 0;
		var handler = new StubHandler();
		var invoker = new HttpRequestInvoker(bound =>
		{
			_ = Interlocked.Increment(ref made);
			return handler;
		});
		using var config = new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://localhost:9200")), invoker, null, null);
		var transport = new DistributedTransport(config);

		var first = await transport.GetAsync<StringResponse>("/");
		var second = await transport.GetAsync<StringResponse>("/");
#if NET8_0_OR_GREATER
		var sync = transport.Get<StringResponse>("/");
		_ = sync.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
#endif

		_ = first.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = first.Body.Should().Contain("stub");
		_ = second.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		_ = made.Should().Be(1, "a handler is made for each set of connection settings, not for each request");
		_ = handler.Sent.Should().BeGreaterThanOrEqualTo(2);
	}

	[Test]
	public void TheHandlerGoesWhenTheConfigurationIsDisposed()
	{
		var handler = new StubHandler();
		var invoker = new HttpRequestInvoker(_ => handler);
		var config = new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://localhost:9200")), invoker, null, null);
		var transport = new DistributedTransport(config);
		_ = transport.Get<StringResponse>("/");

		((IDisposable)config).Dispose();

		_ = handler.Disposed.Should().BeTrue();
	}

	[Test]
	public void ANullFactoryIsRefused() =>
		_ = ((Action)(() => _ = new HttpRequestInvoker((Func<BoundConfiguration, HttpMessageHandler>)null!))).Should().Throw<ArgumentNullException>();
}
#endif

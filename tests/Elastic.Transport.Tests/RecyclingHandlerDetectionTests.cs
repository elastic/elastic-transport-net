// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// The HttpClient handler cache does not exist on .NET Framework, which uses HttpWebRequest, and SocketsHttpHandler is for modern .NET.
#if NET
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// A handler that recycles its own connections is not rotated (rotating it drops its whole pool at once); anything the factory cannot be sure
/// about is rotated, so a change in DNS still comes through.
/// </summary>
public class RecyclingHandlerDetectionTests
{
	private sealed class Wrapper(HttpMessageHandler inner) : DelegatingHandler(inner);

	// not a delegating handler: it may do anything with the handler it was given, or none
	private sealed class Opaque(HttpMessageHandler hidden) : HttpMessageHandler
	{
		private readonly HttpMessageInvoker _invoker = new(hidden);

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
			_invoker.SendAsync(request, cancellationToken);
	}

	private static SocketsHttpHandler Recycling() => new() { PooledConnectionLifetime = TimeSpan.FromMinutes(1) };
	private static SocketsHttpHandler NotRecycling() => new() { PooledConnectionLifetime = Timeout.InfiniteTimeSpan };

	[Test]
	public void ASocketsHttpHandlerWithAFiniteLifetimeRecyclesItsConnections() =>
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(Recycling()).Should().BeTrue();

	[Test]
	public void ASocketsHttpHandlerWithoutOneDoesNot() =>
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(NotRecycling()).Should().BeFalse();

	[Test]
	public void WrappersAroundOneAreSeenThrough() =>
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(new Wrapper(new Wrapper(Recycling()))).Should().BeTrue();

	[Test]
	public void AWrapperAroundAHandlerThatDoesNotRecycleDoesNot()
	{
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(new Wrapper(NotRecycling())).Should().BeFalse();
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(new Wrapper(new HttpClientHandler())).Should().BeFalse();
	}

	[Test]
	public void AHandlerThatIsNotADelegatingHandlerIsNotTrusted() =>
		_ = BoundConfigurationHttpClientFactory.RecyclesItsConnections(new Opaque(Recycling())).Should().BeFalse();

	private static int RemovedWhileInUse(Func<HttpMessageHandler> create)
	{
		using var factory = new BoundConfigurationHttpClientFactory(_ => create());
		var bound = new BoundConfiguration(new TransportConfiguration(new Uri("http://localhost:9200")) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(500) });

		var until = DateTime.UtcNow.AddSeconds(2);
		while (DateTime.UtcNow < until)
		{
			_ = factory.CreateClient(bound);
			Thread.Sleep(20);
		}

		return factory.RemovedHandlers;
	}

	[Test]
	public void AWrappedHandlerThatRecyclesItsConnectionsIsKeptWhileInUse() => _ = RemovedWhileInUse(() => new Wrapper(Recycling())).Should().Be(0);

	[Test]
	public void AHandlerThatDoesNotRecycleIsStillRotatedWhileInUse() => _ = RemovedWhileInUse(() => new Wrapper(NotRecycling())).Should().BeGreaterThan(0);

	[Test]
	public void AHandlerTheFactoryCannotSeeIntoIsStillRotatedWhileInUse() => _ = RemovedWhileInUse(() => new Opaque(Recycling())).Should().BeGreaterThan(0);
}
#endif

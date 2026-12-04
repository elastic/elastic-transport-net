// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// The HttpClient handler cache does not exist on .NET Framework, which uses HttpWebRequest.
#if !NETFRAMEWORK
using System;
using System.Net.Http;
using System.Threading;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>What disposing the handler factory releases: the connection pools it hands out, and the timers that rotate them.</summary>
public class HandlerFactoryDisposeTests
{
	private sealed class Tracked : HttpClientHandler
	{
		public bool Released { get; private set; }

		protected override void Dispose(bool disposing)
		{
			Released = true;
			base.Dispose(disposing);
		}
	}

	private static readonly Uri Node = new("http://localhost:9200");

	[Test]
	public void DisposingTheFactoryDisposesTheHandlersThatAreStillInUse()
	{
		var handler = new Tracked();
		var factory = new BoundConfigurationHttpClientFactory(_ => handler);
		_ = factory.CreateClient(new BoundConfiguration(new TransportConfiguration(Node)));

		factory.Dispose();

		_ = handler.Released.Should().BeTrue("an active handler owns a connection pool and open sockets");
		_ = factory.InUseHandlers.Should().Be(0);
	}

	[Test]
	public void AFactoryThatWasDisposedDoesNotHandOutClients()
	{
		var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler());
		factory.Dispose();

		var create = () => factory.CreateClient(new BoundConfiguration(new TransportConfiguration(Node)));

		_ = create.Should().Throw<ObjectDisposedException>();
	}

	[Test]
	public void ATimerThatFiresAfterDisposalLeavesNothingRunning()
	{
		// A handler about to expire when the factory is disposed must not start the cleanup timer again afterwards.
		var handler = new Tracked();
		var factory = new BoundConfigurationHttpClientFactory(_ => handler);
		_ = factory.CreateClient(new BoundConfiguration(new TransportConfiguration(Node) { DnsRefreshTimeout = TimeSpan.FromMilliseconds(100) }));

		factory.Dispose();
		Thread.Sleep(400);

		_ = factory.InUseHandlers.Should().Be(0);
		_ = factory.RemovedHandlers.Should().Be(0, "its entry was cancelled with the factory, not rotated after it");
	}

	[Test]
	public void DisposingTwiceIsFine()
	{
		var factory = new BoundConfigurationHttpClientFactory(_ => new HttpClientHandler());
		_ = factory.CreateClient(new BoundConfiguration(new TransportConfiguration(Node)));

		factory.Dispose();
		var again = factory.Dispose;

		_ = again.Should().NotThrow();
	}
}
#endif

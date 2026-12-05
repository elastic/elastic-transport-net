// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>
/// A per request configuration that is kept and passed again is bound once; one that is new for every request is bound every time and
/// is not held on to afterwards.
/// </summary>
public class BoundConfigurationCacheTests
{
	private static readonly EndpointPath Path = new(HttpMethod.GET, "/");

	private static (DistributedTransport Transport, List<BoundConfiguration> Bound) Create()
	{
		var bound = new List<BoundConfiguration>();
		var configuration = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker())
		{
			OnConfigurationBound = bound.Add
		};
		return (new DistributedTransport(configuration), bound);
	}

	[Test]
	public async Task AConfigurationThatIsPassedAgainIsBoundOnce()
	{
		var (transport, bound) = Create();
		var config = new RequestConfiguration { ThrowExceptions = false };

		for (var i = 0; i < 5; i++)
			_ = await transport.RequestAsync<VoidResponse>(Path, null, null, config);

		bound.Should().HaveCount(5);
		bound.Should().OnlyContain(b => ReferenceEquals(b, bound[0]));
	}

	[Test]
	public async Task ANewConfigurationForEveryRequestIsNotHeldOn()
	{
		var (transport, bound) = Create();
		bound.Clear();
		var first = await FirstRequestWithAFreshConfiguration(transport);

		// far more configurations than the cache has slots: whatever is held for the first one is gone
		for (var i = 0; i < 10_000; i++)
			_ = await transport.RequestAsync<VoidResponse>(Path, null, null, new RequestConfiguration { ThrowExceptions = false });
		bound.Clear();

		GC.Collect();
		GC.WaitForPendingFinalizers();
		GC.Collect();

		first.TryGetTarget(out _).Should().BeFalse("a configuration that was used once is not kept alive by the transport");
	}

	[MethodImpl(MethodImplOptions.NoInlining)]
	private static async Task<WeakReference<RequestConfiguration>> FirstRequestWithAFreshConfiguration(DistributedTransport transport)
	{
		var config = new RequestConfiguration { ThrowExceptions = false };
		_ = await transport.RequestAsync<VoidResponse>(Path, null, null, config);
		return new WeakReference<RequestConfiguration>(config);
	}
}

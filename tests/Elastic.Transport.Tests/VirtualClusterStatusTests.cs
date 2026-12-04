// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.VirtualizedCluster;

namespace Elastic.Transport.Tests;

public class VirtualClusterStatusTests
{
	[Test]
	[Arguments(200)]
	[Arguments(201)]
	[Arguments(404)]
	public void ASucceedingRuleAnswersWithTheStatusCodeItWasGiven(int status)
	{
		var response = Virtual
			.Elasticsearch
			.Bootstrap(1)
			.ClientCalls(r => r.SucceedAlways(status))
			.StaticNodePool()
			.Settings(s => s.DisablePing().ThrowExceptions(false))
			.ClientCall();

		_ = response.ApiCallDetails.HttpStatusCode.Should().Be(status);
	}

	[Test]
	[Arguments(201)]
	[Arguments(404)]
	public async Task ASucceedingRuleAnswersWithTheStatusCodeItWasGivenAsync(int status)
	{
		var response = await Virtual
			.Elasticsearch
			.Bootstrap(1)
			.ClientCalls(r => r.SucceedAlways(status))
			.StaticNodePool()
			.Settings(s => s.DisablePing().ThrowExceptions(false))
			.ClientCallAsync();

		_ = response.ApiCallDetails.HttpStatusCode.Should().Be(status);
	}
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// The transport against the reference model over every dimension that decides what it does (<see cref="RequestScenario"/>), and the sync
/// path against the async one. Each dimension has its own property, so a failure names where to look.
/// </summary>
public class RequestScenarioProperties
{
	private static void Agrees(RequestScenario s, bool isAsync)
	{
		var actual = ScenarioRunner.Run(s, isAsync);
		var expected = RequestModel.Expected(s);
		_ = actual
			.Calls
			.Should()
			.Equal(expected.Calls, $"the calls made, {(isAsync ? "async" : "sync")}: {s}\nexpected: {expected}\nactual:   {actual}\n{actual.Debug}");
		_ = actual.Success.Should().Be(expected.Success, $"success: {s}\nexpected: {expected}\nactual:   {actual}\n{actual.Debug}");
		_ = actual.DeadPorts.Should().Equal(expected.DeadPorts, $"the nodes taken out of rotation: {s}\nexpected: {expected}\nactual:   {actual}");
		_ = actual.PoolPorts.Should().Equal(expected.PoolPorts, $"the nodes in the pool afterwards: {s}\nexpected: {expected}\nactual:   {actual}");
		_ = (actual.Thrown is not null).Should().Be(expected.Thrown is not null, $"whether the request threw: {s}\nexpected: {expected}\nactual:   {actual}");
	}

	private static void Check(RequestScenario.Axes axes, int iter = 500) =>
		RequestScenario.Generator(axes).Sample(
			s =>
			{
				// the synchronous API has no token to cancel, so a cancelling scenario is judged on the async path only
				Agrees(s with { CancelAtCall = null }, isAsync: false);
				Agrees(s, isAsync: true);
			},
			iter: iter
		);

	/// <summary>Step 1: the pool kinds, with what each node answers to the request.</summary>
	[Test]
	public void EveryPoolKindWalksItsNodesAsTheDiagramsSay() => Check(RequestScenario.Axes.Pools);

	/// <summary>Step 3: per-request overrides on top: the retry budget, a forced node, allowed status codes.</summary>
	[Test]
	public void PerRequestOverridesAreHonouredOnEveryPool() => Check(RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides);

	/// <summary>Step 4: calls that take time, against the request's overall time budget.</summary>
	[Test]
	public void TheTimeBudgetEndsTheWalk() => Check(RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing);

	/// <summary>Step 5a: a node is pinged before its first use.</summary>
	[Test]
	public void NodesArePingedBeforeTheirFirstUse() =>
		Check(RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing | RequestScenario.Axes.Ping);

	/// <summary>Step 5b: sniffing, on start-up, when the cluster information is stale, and after a node failed.</summary>
	[Test]
	public void SniffingKeepsTheTopologyFresh() =>
		Check(
			RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing | RequestScenario.Axes.Ping | RequestScenario.Axes.Sniff
		);

	/// <summary>Step 6: the caller gives up in the middle of the walk.</summary>
	[Test]
	public void CancellationStopsTheRequestWhereverItHappens() => Check(RequestScenario.Axes.All);
}

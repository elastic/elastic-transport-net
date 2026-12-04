// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// The old request pipeline diagram against the transport: for a request on a pool nobody used, the diagram says which calls are made and
/// how the request ends. <see cref="Dialect.Shipped"/> is the diagram with the differences that were decided on, and must agree.
/// </summary>
public class DiagramProperties
{
	// what the diagram knows about: no forced node (a request of its own kind), no cancellation
	private static readonly Gen<RequestScenario> Scenarios = RequestScenario.Generator(
		RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing | RequestScenario.Axes.Ping | RequestScenario.Axes.Sniff
	).Where(s => s.ForceNode is null);

	internal static Exit ExitOf(Outcome o) => o.Failure switch
	{
		null when o.Thrown is null && o.Success => Exit.Success,
		"BadAuthentication" => Exit.BadAuth,
		// a ping that failed is a bad response of that node, with a reason of its own
		"BadResponse" or "BadRequest" or "PingFailure" => Exit.BadResponse,
		"MaxRetriesReached" => Exit.MaxRetry,
		"MaxTimeoutReached" => Exit.RetryTimeout,
		"SniffFailure" or "CouldNotStartSniffOnStartup" => Exit.BadSniff,
		_ => throw new InvalidOperationException($"No exit of the diagram for: {o}")
	};

	private static void Agrees(RequestScenario s, Dialect dialect, bool isAsync)
	{
		var actual = ScenarioRunner.Run(s, isAsync, throwExceptions: true);
		var (calls, exit) = DiagramSpec.Run(s, dialect);
		var because = $"{s}\ndiagram: calls=[{string.Join(" ", calls)}] exit={exit}\nactual:  {actual}\n{actual.Debug}";
		_ = actual.Calls.Should().Equal(calls, "the calls made, " + (isAsync ? "async" : "sync") + ": " + because);
		_ = ExitOf(actual).Should().Be(exit, "how the request ended: " + because);
	}

	[Test]
	public void TheShippedTransportEndsEveryRequestAsTheDiagramDoes() => Scenarios.Sample(s => Agrees(s, Dialect.Shipped, isAsync: true), iter: 1000);

	[Test]
	public void TheSyncTransportEndsEveryRequestAsTheDiagramDoes() =>
		Scenarios.Sample(s => Agrees(s with { CancelAtCall = null }, Dialect.Shipped, isAsync: false), iter: 500);

	/// <summary>
	/// A difference from the diagram that no request can show is not a difference: for each switch of the dialect there must be a request
	/// the diagram and its shipped reading end differently (and the property above says the transport follows the shipped one).
	/// </summary>
	[Test]
	public void EveryDifferenceFromTheDiagramShowsInSomeRequest()
	{
		var differences = new (string Name, Func<Dialect, Dialect> Flip)[]
		{
			(nameof(Dialect.CapsDefaultRetriesAtThree), d => d with { CapsDefaultRetriesAtThree = true }),
			(nameof(Dialect.StaleCheckSkipsFirstUse), d => d with { StaleCheckSkipsFirstUse = true }),
			(nameof(Dialect.HousekeepingSniffFailureEndsRequest), d => d with { HousekeepingSniffFailureEndsRequest = true }),
			(nameof(Dialect.EmptySniffTriesNextNode), d => d with { EmptySniffTriesNextNode = true }),
			(nameof(Dialect.SniffAsksDeadNodes), d => d with { SniffAsksDeadNodes = true }),
			(nameof(Dialect.SniffBadAuthEndsWithBadAuth), d => d with { SniffBadAuthEndsWithBadAuth = true })
		};
		var shown = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();

		Scenarios.Sample(
			s =>
			{
				var (calls, exit) = DiagramSpec.Run(s, Dialect.Shipped);
				foreach (var (name, flip) in differences)
				{
					var (otherCalls, otherExit) = DiagramSpec.Run(s, flip(Dialect.Shipped));
					if (otherExit != exit || !otherCalls.SequenceEqual(calls))
						_ = shown.TryAdd(name, s.ToString());
				}
			},
			iter: 20_000
		);

		_ = differences.Select(d => d.Name).Where(n => !shown.ContainsKey(n)).Should().BeEmpty("each of these is a difference no generated request can see");
	}
}

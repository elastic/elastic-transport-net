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
	// what the diagram knows about: no forced node (a request of its own kind), no cancellation, and a sniff that finds a pool to switch to
	private static readonly Gen<RequestScenario> Scenarios = RequestScenario.Generator(RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing | RequestScenario.Axes.Ping | RequestScenario.Axes.Sniff)
		.Where(s => s.ForceNode is null && s.SniffResult.Length > 0);

	internal static Exit ExitOf(Outcome o) =>
		o.Failure switch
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
	public void TheShippedTransportEndsEveryRequestAsTheDiagramDoes() =>
		Scenarios.Sample(s => Agrees(s, Dialect.Shipped, isAsync: true), iter: 1000);

	[Test]
	public void TheSyncTransportEndsEveryRequestAsTheDiagramDoes() =>
		Scenarios.Sample(s => Agrees(s with { CancelAtCall = null }, Dialect.Shipped, isAsync: false), iter: 500);
}

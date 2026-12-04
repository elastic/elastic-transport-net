// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>The audit trail is what people read to find out what a request did: for every call it says what the node answered, in order.</summary>
public class AuditTrailProperties
{
	private static readonly Gen<RequestScenario> Scenarios = RequestScenario.Generator(RequestScenario.Axes.Pools | RequestScenario.Axes.Overrides | RequestScenario.Axes.Timing | RequestScenario.Axes.Ping | RequestScenario.Axes.Sniff)
		.Where(s => s.SniffResult.Length > 0);

	private static void Tells(RequestScenario s, bool isAsync, bool throwExceptions)
	{
		var actual = ScenarioRunner.Run(s, isAsync, throwExceptions);
		if (actual.Audited is null)
			return; // a request that ends before it has a trail (the start-up sniff failing) has none to compare

		var because = $"{s}\nexpected: [{string.Join(" ", actual.ExpectedAudit!.Select(e => $"{e.Event}@{e.Port}"))}]\nactual:   [{string.Join(" ", actual.Audited.Select(e => $"{e.Event}@{e.Port}"))}]";
		_ = actual.Audited.Select(a => $"{a.Event}@{a.Port}").Should().Equal(actual.ExpectedAudit!.Select(e => $"{e.Event}@{e.Port}"), because);
	}

	[Test]
	public void TheAuditTrailSaysWhatEveryNodeAnswered() => Scenarios.Sample(s => Tells(s, isAsync: true, throwExceptions: false), iter: 1000);

	[Test]
	public void TheAuditTrailOfARequestThatThrowsSaysItToo() => Scenarios.Sample(s => Tells(s, isAsync: true, throwExceptions: true), iter: 500);

	[Test]
	public void TheSyncAuditTrailSaysTheSame() => Scenarios.Sample(s => Tells(s with { CancelAtCall = null }, isAsync: false, throwExceptions: false), iter: 500);
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Transport.VirtualizedCluster.Rules;

/// <summary>A rule describing how a <see cref="Components.VirtualCluster"/> answers pings.</summary>
public sealed class PingRule : RuleBase<PingRule>
{
	private IRule Self => this;

	/// <summary>The ping fails for <paramref name="times"/>.</summary>
	/// <param name="times">How many pings the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with.</param>
	public PingRule Fails(RuleOption<TimesHelper.AllTimes, int> times, RuleOption<Exception, int>? errorState = null)
	{
		Self.Times = times;
		Self.Succeeds = false;
		Self.Return = errorState;
		return this;
	}

	/// <summary>The ping succeeds for <paramref name="times"/>.</summary>
	/// <param name="times">How many pings the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="validResponseCode">The HTTP status code to answer with.</param>
	public PingRule Succeeds(RuleOption<TimesHelper.AllTimes, int> times, int? validResponseCode = 200)
	{
		Self.Times = times;
		Self.Succeeds = true;
		Self.Return = validResponseCode is { } code ? new RuleOption<Exception, int>(code) : null;
		return this;
	}

	/// <summary>Every ping succeeds.</summary>
	/// <param name="validResponseCode">The HTTP status code to answer with.</param>
	public PingRule SucceedAlways(int? validResponseCode = 200) => Succeeds(TimesHelper.Always, validResponseCode);

	/// <summary>Every ping fails.</summary>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with.</param>
	public PingRule FailAlways(RuleOption<Exception, int>? errorState = null) => Fails(TimesHelper.Always, errorState);
}

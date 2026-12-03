// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Transport.VirtualizedCluster.Components;

namespace Elastic.Transport.VirtualizedCluster.Rules;

/// <summary>A rule describing how a <see cref="Components.VirtualCluster"/> answers sniffs.</summary>
public interface ISniffRule : IRule
{
	/// <summary> The new cluster state after the sniff returns </summary>
	VirtualCluster NewClusterState { get; set; }
}

/// <summary>A rule describing how a <see cref="Components.VirtualCluster"/> answers sniffs, and what the cluster looks like afterwards.</summary>
public sealed class SniffRule : RuleBase<SniffRule>, ISniffRule
{
	VirtualCluster ISniffRule.NewClusterState { get; set; }
	private ISniffRule Self => this;

	/// <summary>The sniff fails for <paramref name="times"/>.</summary>
	/// <param name="times">How many sniffs the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with.</param>
	public SniffRule Fails(RuleOption<TimesHelper.AllTimes, int> times, RuleOption<Exception, int>? errorState = null)
	{
		Self.Times = times;
		Self.Succeeds = false;
		Self.Return = errorState;
		return this;
	}

	/// <summary>The sniff succeeds for <paramref name="times"/>, answering with HTTP 200.</summary>
	/// <param name="times">How many sniffs the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="cluster">The cluster to report as the new state of the cluster, or null.</param>
	public SniffRule Succeeds(RuleOption<TimesHelper.AllTimes, int> times, VirtualCluster cluster = null)
	{
		Self.Times = times;
		Self.Succeeds = true;
		Self.NewClusterState = cluster;
		Self.Return = 200;
		return this;
	}

	/// <summary>Every sniff succeeds.</summary>
	/// <param name="cluster">The cluster to report as the new state of the cluster, or null.</param>
	public SniffRule SucceedAlways(VirtualCluster cluster = null) => Succeeds(TimesHelper.Always, cluster);

	/// <summary>Every sniff fails.</summary>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with.</param>
	public SniffRule FailAlways(RuleOption<Exception, int>? errorState = null) => Fails(TimesHelper.Always, errorState);
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Transport.VirtualizedCluster.Rules;

/// <summary>How many times a rule stays valid, for the rules of a <see cref="Components.VirtualCluster"/>: <see cref="Always"/>, <see cref="Once"/>, <see cref="Twice"/> or <see cref="Times"/>.</summary>
public static class TimesHelper
{
	/// <summary>The rule never runs out.</summary>
	public static readonly AllTimes Always = new();
	/// <summary>The rule is valid for one call.</summary>
	public static readonly int Once;
	/// <summary>The rule is valid for two calls.</summary>
	public static readonly int Twice = 1;

	/// <summary>The rule is valid for <paramref name="n"/> calls (at least one).</summary>
	/// <param name="n">The number of calls.</param>
	public static int Times(int n) => Math.Max(0, n - 1);

	/// <summary>The marker type of <see cref="Always"/>: a rule option holds either this or a number of times.</summary>
	public class AllTimes
	{
		internal AllTimes()
		{ }
	}
}

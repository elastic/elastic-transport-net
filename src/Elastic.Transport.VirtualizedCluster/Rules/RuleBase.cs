// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;

namespace Elastic.Transport.VirtualizedCluster.Rules;

/// <summary>What a rule of a <see cref="Components.VirtualCluster"/> describes: when it applies, what it answers and how often.</summary>
public interface IRule
{
	/// <summary>The value or exception to return after the call succeeds</summary>
	RuleOption<Exception, int>? AfterSucceeds { get; set; }

	/// <summary>This rule is constrain on the node with this port number</summary>
	int? OnPort { get; set; }

	/// <summary>Optional predicate to constrain this rule to requests matching a specific path</summary>
	Func<string, bool> PathFilter { get; set; }

	/// <summary> Either a hard exception or soft HTTP error code</summary>
	[SuppressMessage("Naming", "CA1716:Identifiers should not match keywords")]
	RuleOption<Exception, int>? Return { get; set; }

	/// <summary>Set an explicit return content type for the API call</summary>
	string ReturnContentType { get; set; }

	/// <summary>Explicitly set the bytes returned by the API call, optional.</summary>
	byte[] ReturnResponse { get; set; }

	/// <summary>Whether this rule describes an API call succeeding or not</summary>
	bool Succeeds { get; set; }

	/// <summary>Simulate a long running call</summary>
	TimeSpan? Takes { get; set; }

	/// <summary> The number of times this rule stays valid after being called</summary>
	RuleOption<TimesHelper.AllTimes, int> Times { get; set; }

	/// <summary> The amount of times this rule has been executed</summary>
	int ExecuteCount { get; }

	/// <summary> Mark a rule as executed </summary>
	void RecordExecuted();
}

/// <summary>The part of a rule that is the same for client calls, pings and sniffs, with the fluent methods that set it.</summary>
/// <typeparam name="TRule">The rule itself, so the methods can return it.</typeparam>
public abstract class RuleBase<TRule> : IRule
	where TRule : RuleBase<TRule>, IRule
{
	private int _executeCount;
	RuleOption<Exception, int>? IRule.AfterSucceeds { get; set; }
	int? IRule.OnPort { get; set; }
	Func<string, bool> IRule.PathFilter { get; set; }
	RuleOption<Exception, int>? IRule.Return { get; set; }
	string IRule.ReturnContentType { get; set; }
	byte[] IRule.ReturnResponse { get; set; }
	private IRule Self => this;
	bool IRule.Succeeds { get; set; }
	TimeSpan? IRule.Takes { get; set; }
	RuleOption<TimesHelper.AllTimes, int> IRule.Times { get; set; }

	int IRule.ExecuteCount => _executeCount;

	void IRule.RecordExecuted() => Interlocked.Increment(ref _executeCount);

	/// <summary>Constrain this rule to the node with this port number.</summary>
	/// <param name="port">The port of the node.</param>
	public TRule OnPort(int port)
	{
		Self.OnPort = port;
		return (TRule)this;
	}

	/// <summary>Constrain this rule to requests whose path contains <paramref name="pathContains"/></summary>
	public TRule OnPath(string pathContains)
	{
		Self.PathFilter = p => p.Contains(pathContains, StringComparison.OrdinalIgnoreCase);
		return (TRule)this;
	}

	/// <summary>Constrain this rule to requests whose path satisfies <paramref name="pathPredicate"/></summary>
	public TRule OnPath(Func<string, bool> pathPredicate)
	{
		Self.PathFilter = pathPredicate;
		return (TRule)this;
	}

	/// <summary>Simulate a call that takes <paramref name="span"/> to answer.</summary>
	/// <param name="span">How long the call takes.</param>
	public TRule Takes(TimeSpan span)
	{
		Self.Takes = span;
		return (TRule)this;
	}

	/// <summary>Answer with <paramref name="response"/>, serialized as JSON.</summary>
	/// <param name="response">The object to serialize into the body of the response.</param>
	/// <typeparam name="T">The type of the response.</typeparam>
	public TRule ReturnResponse<T>(T response)
		where T : class
	{
		byte[] r;
		using (var ms = TransportConfiguration.DefaultMemoryStreamFactory.Create())
		{
			LowLevelRequestResponseSerializer.Instance.Serialize(response, ms);
			r = ms.ToArray();
		}
		Self.ReturnResponse = r;
		Self.ReturnContentType = BoundConfiguration.DefaultContentType;
		return (TRule)this;
	}

	/// <summary>Answer with exactly these bytes.</summary>
	/// <param name="response">The body of the response.</param>
	/// <param name="responseContentType">The content type of the response.</param>
	public TRule ReturnByteResponse(byte[] response, string responseContentType = BoundConfiguration.DefaultContentType)
	{
		Self.ReturnResponse = response;
		Self.ReturnContentType = responseContentType;
		return (TRule)this;
	}
}

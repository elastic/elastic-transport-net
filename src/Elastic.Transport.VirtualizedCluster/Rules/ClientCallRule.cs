// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#if !NETFRAMEWORK
using System;
using TheException = System.Net.Http.HttpRequestException;
#else
using System;
using TheException = System.Net.WebException;
#endif

namespace Elastic.Transport.VirtualizedCluster.Rules;

/// <summary>A rule for the API calls a <see cref="Components.VirtualCluster"/> receives, as opposed to its pings and sniffs.</summary>
public interface IClientCallRule : IRule { }

/// <summary>A rule describing how a <see cref="Components.VirtualCluster"/> answers API calls: success or failure, for how many calls, on which node or path.</summary>
public sealed class ClientCallRule : RuleBase<ClientCallRule>, IClientCallRule
{
	private IClientCallRule Self => this;

	/// <summary>The call fails for <paramref name="times"/>.</summary>
	/// <param name="times">How many calls the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with; by default a connection exception.</param>
	public ClientCallRule Fails(RuleOption<TimesHelper.AllTimes, int> times, RuleOption<Exception, int>? errorState = null)
	{
		Self.Times = times;
		Self.Succeeds = false;
		Self.Return = errorState ?? new RuleOption<Exception, int>(new TheException());
		return this;
	}

	/// <summary>The call succeeds for <paramref name="times"/>.</summary>
	/// <param name="times">How many calls the rule is valid for, or <see cref="TimesHelper.Always"/>.</param>
	/// <param name="validResponseCode">The HTTP status code to answer with.</param>
	public ClientCallRule Succeeds(RuleOption<TimesHelper.AllTimes, int> times, int? validResponseCode = 200)
	{
		Self.Times = times;
		Self.Succeeds = true;
		Self.Return = validResponseCode is { } code ? new RuleOption<Exception, int>(code) : null;
		return this;
	}

	/// <summary>What the cluster does once the rule has run out after succeeding: an exception to throw or a status code to answer with.</summary>
	/// <param name="errorState">An exception or an HTTP status code.</param>
	public ClientCallRule AfterSucceeds(RuleOption<Exception, int>? errorState = null)
	{
		Self.AfterSucceeds = errorState;
		return this;
	}

	/// <summary>Once the rule has run out after succeeding, the cluster throws a connection exception.</summary>
	public ClientCallRule ThrowsAfterSucceeds()
	{
		Self.AfterSucceeds = new TheException();
		return this;
	}

	/// <summary>Every call succeeds, for as long as the rule is the first that applies.</summary>
	/// <param name="validResponseCode">The HTTP status code to answer with.</param>
	public ClientCallRule SucceedAlways(int? validResponseCode = 200) => Succeeds(TimesHelper.Always, validResponseCode);

	/// <summary>Every call fails, for as long as the rule is the first that applies.</summary>
	/// <param name="errorState">An exception to throw or an HTTP status code to answer with; by default a connection exception.</param>
	public ClientCallRule FailAlways(RuleOption<Exception, int>? errorState = null) => Fails(TimesHelper.Always, errorState);
}

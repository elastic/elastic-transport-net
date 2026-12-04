// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Elastic.Transport.VirtualizedCluster.Extensions;

namespace Elastic.Transport.VirtualizedCluster.Audit;

/// <summary>
/// Runs calls against a <see cref="Components.VirtualizedCluster"/>, once synchronously and once asynchronously, and asserts the audit trail
/// of each against what a <see cref="ClientCall"/> says it should be.
/// </summary>
public sealed class Auditor
{
	private Components.VirtualizedCluster _cluster;
	private Components.VirtualizedCluster _clusterAsync;

	/// <summary>Creates an auditor that builds its clusters with <paramref name="setup"/>, one for the synchronous and one for the asynchronous path.</summary>
	/// <param name="setup">Creates a fresh cluster.</param>
	public Auditor(Func<Components.VirtualizedCluster> setup) => Cluster = setup;

	private Auditor(Components.VirtualizedCluster cluster, Components.VirtualizedCluster clusterAsync)
	{
		_cluster = cluster;
		_clusterAsync = clusterAsync;
		StartedUp = true;
	}

	// The auditor that continues on the clusters of this one, with its hooks: they are documented as called for every call, and the start-up
	// hooks stay silent because it has started up.
	private Auditor(Components.VirtualizedCluster cluster, Components.VirtualizedCluster clusterAsync, Auditor previous) : this(cluster, clusterAsync)
	{
		AssertPoolAfterCall = previous.AssertPoolAfterCall;
		AssertPoolAfterStartup = previous.AssertPoolAfterStartup;
		AssertPoolBeforeCall = previous.AssertPoolBeforeCall;
		AssertPoolBeforeStartup = previous.AssertPoolBeforeStartup;
	}

	/// <summary>Called with the node pool after every call, on both paths.</summary>
	public Action<NodePool> AssertPoolAfterCall { get; set; }
	/// <summary>Called with the node pool after the first call (the startup), on both paths.</summary>
	public Action<NodePool> AssertPoolAfterStartup { get; set; }

	/// <summary>Called with the node pool before every call, on both paths.</summary>
	public Action<NodePool> AssertPoolBeforeCall { get; set; }
	/// <summary>Called with the node pool before the first call (the startup), on both paths.</summary>
	public Action<NodePool> AssertPoolBeforeStartup { get; set; }

	/// <summary>The audit trail of the last asynchronous call.</summary>
	public IEnumerable<Diagnostics.Auditing.Audit> AsyncAuditTrail { get; set; }
	/// <summary>The audit trail of the last synchronous call.</summary>
	public IEnumerable<Diagnostics.Auditing.Audit> AuditTrail { get; set; }
	/// <summary>Creates the cluster the calls are made against.</summary>
	public Func<Components.VirtualizedCluster> Cluster { get; }

	/// <summary>The response of the last synchronous call.</summary>
	public TransportResponse Response { get; internal set; }
	/// <summary>The response of the last asynchronous call.</summary>
	public TransportResponse ResponseAsync { get; internal set; }

	private bool StartedUp { get; }

	/// <summary>Moves the clock of both clusters, for example to let a dead node's timeout pass.</summary>
	/// <param name="selector">Gives the new time from the current one.</param>
	public void ChangeTime(Func<DateTimeOffset, DateTimeOffset> selector)
	{
		_cluster ??= Cluster();
		_clusterAsync ??= Cluster();

		_cluster.ChangeTime(selector);
		_clusterAsync.ChangeTime(selector);
	}

	/// <summary>Makes the first call on both paths, checking the pools around it but not the audit trail.</summary>
	/// <param name="callTrace">The overrides for the call, if any.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceStartup(ClientCall callTrace = null)
	{
		//synchronous code path
		_cluster ??= Cluster();
		if (!StartedUp)
			AssertPoolBeforeStartup?.Invoke(_cluster.ConnectionPool);
		AssertPoolBeforeCall?.Invoke(_cluster.ConnectionPool);
		Response = _cluster.ClientCall(callTrace?.RequestOverrides);
		AuditTrail = Response.ApiCallDetails.AuditTrail;
		if (!StartedUp)
			AssertPoolAfterStartup?.Invoke(_cluster.ConnectionPool);
		AssertPoolAfterCall?.Invoke(_cluster.ConnectionPool);

		//async code path
		_clusterAsync ??= Cluster();
		if (!StartedUp)
			AssertPoolBeforeStartup?.Invoke(_clusterAsync.ConnectionPool);
		AssertPoolBeforeCall?.Invoke(_clusterAsync.ConnectionPool);
		ResponseAsync = await _clusterAsync.ClientCallAsync(callTrace?.RequestOverrides).ConfigureAwait(false);
		AsyncAuditTrail = ResponseAsync.ApiCallDetails.AuditTrail;
		if (!StartedUp)
			AssertPoolAfterStartup?.Invoke(_clusterAsync.ConnectionPool);
		AssertPoolAfterCall?.Invoke(_clusterAsync.ConnectionPool);
		return new Auditor(_cluster, _clusterAsync, this);
	}

	/// <summary>Makes a call on both paths and asserts its audit trails and response against <paramref name="callTrace"/>.</summary>
	/// <param name="callTrace">What the call is expected to do.</param>
	/// <param name="nthCall">The position of the call, used in the failure messages.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceCall(ClientCall callTrace, int nthCall = 0)
	{
		_ = await TraceStartup(callTrace).ConfigureAwait(false);
		return AssertAuditTrails(callTrace, nthCall);
	}

#pragma warning disable 1998 // Async method lacks 'await' operators and will run synchronously
	private async Task TraceException<TException>(ClientCall callTrace, Action<TException> assert)
#pragma warning restore 1998 // Async method lacks 'await' operators and will run synchronously
	where TException : TransportException
	{
		_cluster ??= Cluster();
		_cluster.ClientThrows(true);
		AssertPoolBeforeCall?.Invoke(_cluster.ConnectionPool);

		void Call() => Response = _cluster.ClientCall(callTrace?.RequestOverrides);

		var exception = TryCall(Call, assert);
		assert(exception);

		AuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_cluster.ConnectionPool);

		_clusterAsync ??= Cluster();
		_clusterAsync.ClientThrows(true);

		async Task CallAsync() => ResponseAsync = await _clusterAsync.ClientCallAsync(callTrace?.RequestOverrides).ConfigureAwait(false);

		exception = await TryCallAsync(CallAsync, assert).ConfigureAwait(false);
		assert(exception);

		AsyncAuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_clusterAsync.ConnectionPool);
	}

	/// <summary>Expects the call to throw a <see cref="TransportException"/>, and to return one as the original exception when throwing is off.</summary>
	/// <param name="callTrace">The overrides for the call, if any.</param>
	/// <param name="assert">Asserts the exception.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceElasticsearchException(ClientCall callTrace, Action<TransportException> assert)
	{
		await TraceException(callTrace, assert).ConfigureAwait(false);
		var audit = new Auditor(_cluster, _clusterAsync);
		return await audit.TraceElasticsearchExceptionOnResponse(callTrace, assert).ConfigureAwait(false);
	}

	/// <summary>Expects the call to throw an <see cref="UnexpectedTransportException"/>.</summary>
	/// <param name="callTrace">The overrides for the call, if any.</param>
	/// <param name="assert">Asserts the exception.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceUnexpectedTransportException(ClientCall callTrace, Action<UnexpectedTransportException> assert)
	{
		await TraceException(callTrace, assert).ConfigureAwait(false);
		return new Auditor(_cluster, _clusterAsync, this);
	}

#pragma warning disable 1998
	/// <summary>With throwing off, expects a failed response whose original exception is a <see cref="TransportException"/>.</summary>
	/// <param name="callTrace">The overrides for the call, if any.</param>
	/// <param name="assert">Asserts the exception.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceElasticsearchExceptionOnResponse(ClientCall callTrace, Action<TransportException> assert)
#pragma warning restore 1998
	{
		_cluster ??= Cluster();
		_cluster.ClientThrows(false);
		AssertPoolBeforeCall?.Invoke(_cluster.ConnectionPool);

		void Call() => Response = _cluster.ClientCall(callTrace?.RequestOverrides);

		Call();

		if (Response.ApiCallDetails.HasSuccessfulStatusCodeAndExpectedContentType)
			throw new Exception("Expected call to not be valid");

		if (Response.ApiCallDetails.OriginalException is not TransportException exception)
			throw new Exception("OriginalException on response is not expected TransportException");

		assert(exception);

		AuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_cluster.ConnectionPool);

		_clusterAsync ??= Cluster();
		_clusterAsync.ClientThrows(false);

		async Task CallAsync() => ResponseAsync = await _clusterAsync.ClientCallAsync(callTrace?.RequestOverrides).ConfigureAwait(false);

		await CallAsync().ConfigureAwait(false);
		if (Response.ApiCallDetails.HasSuccessfulStatusCodeAndExpectedContentType)
			throw new Exception("Expected call to not be valid");
		exception = ResponseAsync.ApiCallDetails.OriginalException as TransportException;
		if (exception == null)
			throw new Exception("OriginalException on response is not expected TransportException");
		assert(exception);

		AsyncAuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_clusterAsync.ConnectionPool);
		var audit = new Auditor(_cluster, _clusterAsync);

		return audit;
	}

#pragma warning disable 1998
	/// <summary>Expects the call to throw an <see cref="UnexpectedTransportException"/>, without changing whether the cluster throws.</summary>
	/// <param name="callTrace">The overrides for the call, if any.</param>
	/// <param name="assert">Asserts the exception.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceUnexpectedException(ClientCall callTrace, Action<UnexpectedTransportException> assert)
#pragma warning restore 1998
	{
		_cluster ??= Cluster();
		AssertPoolBeforeCall?.Invoke(_cluster.ConnectionPool);

		void Call() => Response = _cluster.ClientCall(callTrace?.RequestOverrides);

		var exception = TryCall(Call, assert);
		assert(exception);

		AuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_cluster.ConnectionPool);

		_clusterAsync ??= Cluster();

		async Task CallAsync() => ResponseAsync = await _clusterAsync.ClientCallAsync(callTrace?.RequestOverrides).ConfigureAwait(false);

		exception = await TryCallAsync(CallAsync, assert).ConfigureAwait(false);
		assert(exception);

		AsyncAuditTrail = exception.AuditTrail;
		AssertPoolAfterCall?.Invoke(_clusterAsync.ConnectionPool);
		return new Auditor(_cluster, _clusterAsync, this);
	}

	private Auditor AssertAuditTrails(ClientCall callTrace, int nthCall)
	{
		var nl = Environment.NewLine;

		if (AuditTrail is ICollection<Diagnostics.Auditing.Audit> at && AsyncAuditTrail is ICollection<Diagnostics.Auditing.Audit> ata && at.Count != ata.Count)
			throw new Exception($"{nthCall} has a mismatch between sync and async. {nl}async:{AuditTrail}{nl}sync:{AsyncAuditTrail}");
		else if (AuditTrail.Count() != AsyncAuditTrail.Count())
			throw new Exception($"{nthCall} has a mismatch between sync and async. {nl}async:{AuditTrail}{nl}sync:{AsyncAuditTrail}");

		AssertTrailOnResponse(callTrace, AuditTrail, true, nthCall);
		AssertTrailOnResponse(callTrace, AuditTrail, false, nthCall);

		callTrace.AssertResponse?.Invoke(Response);
		callTrace.AssertResponse?.Invoke(ResponseAsync);

		callTrace.AssertPoolAfterCall?.Invoke(_cluster.ConnectionPool);
		callTrace.AssertPoolAfterCall?.Invoke(_clusterAsync.ConnectionPool);
		return new Auditor(_cluster, _clusterAsync, this);
	}


	/// <summary>Makes <paramref name="numberOfCalls"/> calls and throws an exception whose message lists each one's audit trail, to see what a cluster does while writing a test.</summary>
	/// <param name="numberOfCalls">The number of calls to make.</param>
	public void VisualizeCalls(int numberOfCalls)
	{
		var cluster = _cluster ?? Cluster();
		var messages = new List<string>(numberOfCalls * 2);
		for (var i = 0; i < numberOfCalls; i++)
		{
			var call = cluster.ClientCall();
			var d = call.ApiCallDetails;
			var actualAuditTrail = AuditTrailToString(d.AuditTrail);
			messages.Add($"{d.HttpMethod.GetStringValue()} ({d.Uri?.Port}) (status: {d.HttpStatusCode})");
			messages.Add(actualAuditTrail);
		}
		throw new Exception(string.Join(Environment.NewLine, messages));
	}

	private static string AuditTrailToString(IEnumerable<Diagnostics.Auditing.Audit> auditTrail)
	{
		var actualAuditTrail = auditTrail.Aggregate(new StringBuilder(), (sb, a) => sb.AppendLine($"-> {a}"), sb => sb.ToString());
		return actualAuditTrail;
	}

	/// <summary>Makes the calls in order with <see cref="TraceCall"/>.</summary>
	/// <param name="audits">What each call is expected to do.</param>
	/// <returns>An auditor that continues on the same clusters.</returns>
	public async Task<Auditor> TraceCalls(params ClientCall[] audits)
	{
		var auditor = this;
		foreach (var a in audits.Select((a, i) => new { a, i }))
			auditor = await auditor.TraceCall(a.a, a.i).ConfigureAwait(false);
		return auditor;
	}

	private static void AssertTrailOnResponse(ClientCall callTrace, IEnumerable<Diagnostics.Auditing.Audit> auditTrail, bool sync, int nthCall)
	{
		var typeOfTrail = (sync ? "synchronous" : "asynchronous") + " audit trail";
		var nthClientCall = (nthCall + 1).ToOrdinal();

		var audits = auditTrail as Diagnostics.Auditing.Audit[] ?? auditTrail.ToArray();
		var actualAuditTrail = audits.Aggregate(new StringBuilder(Environment.NewLine), (sb, a) => sb.AppendLine($"-> {a}"), sb => sb.ToString());

		var traceEvents = callTrace.Select(c => c.Event).ToList();
		var auditEvents = audits.Select(a => a.Event).ToList();
		if (!traceEvents.SequenceEqual(auditEvents))
			throw new Exception($"the {nthClientCall} client call's {typeOfTrail} should assert ALL audit trail items{actualAuditTrail}");

		foreach (var t in audits.Select((a, i) => new { a, i }))
		{
			var i = t.i;
			var audit = t.a;
			var nthAuditTrailItem = (i + 1).ToOrdinal();
			var because = $"thats the {{0}} specified on the {nthAuditTrailItem} item in the {nthClientCall} client call's {typeOfTrail}";
			var c = callTrace[i];
			if (audit.Event != c.Event)
				throw new Exception(string.Format(because, "event"));
			if (c.Port.HasValue && audit.Node?.Uri.Port != c.Port.Value)
				throw new Exception(string.Format(because, "port"));

			c.SimpleAssert?.Invoke(audit);
			c.AssertWithBecause?.Invoke(string.Format(because, "custom assertion"), audit);
		}

		if (auditTrail is ICollection<Diagnostics.Auditing.Audit> at && callTrace.Count != at.Count)
			throw new Exception($"callTrace has {callTrace.Count} items. Actual auditTrail {actualAuditTrail}");
		else if (callTrace.Count != audits.Length)
			throw new Exception($"callTrace has {callTrace.Count} items. Actual auditTrail {actualAuditTrail}");
	}

	private static TException TryCall<TException>(Action call, Action<TException> assert) where TException : TransportException
	{
		TException exception = null;
		try
		{
			call();
		}
		catch (TException ex)
		{
			exception = ex;
			assert(ex);
		}
		if (exception is null)
			throw new Exception("No exception happened while one was expected");

		return exception;
	}
	private static async Task<TException> TryCallAsync<TException>(Func<Task> call, Action<TException> assert) where TException : TransportException
	{
		TException exception = null;
		try
		{
			await call().ConfigureAwait(false);
		}
		catch (TException ex)
		{
			exception = ex;
			assert(ex);
		}
		if (exception is null)
			throw new Exception("No exception happened while one was expected");

		return exception;
	}

}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using Elastic.Transport.Diagnostics.Auditing;

namespace Elastic.Transport.VirtualizedCluster.Audit;

/// <summary>What one call to a <see cref="Components.VirtualizedCluster"/> is expected to do: the audit events it produces, in order, and optionally assertions on the pool and the response. Written with collection initializer syntax.</summary>
public sealed class ClientCall : List<CallTraceState>
{
	/// <summary>An expected call that uses the configuration of the cluster.</summary>
	public ClientCall()
	{ }

	/// <summary>An expected call made with its own request configuration.</summary>
	/// <param name="requestOverrides">Builds the request configuration of the call.</param>
	public ClientCall(Func<RequestConfigurationDescriptor, IRequestConfiguration> requestOverrides) => RequestOverrides = requestOverrides;

	/// <summary>Called with the node pool once the call is over.</summary>
	public Action<NodePool> AssertPoolAfterCall { get; private set; }
	/// <summary>Called with the response of the call, on both paths.</summary>
	public Action<TransportResponse> AssertResponse { get; private set; }
	/// <summary>Builds the request configuration of the call, if it has its own.</summary>
	public Func<RequestConfigurationDescriptor, IRequestConfiguration> RequestOverrides { get; }

	/// <summary>Expects <paramref name="key"/> next, and asserts on its audit.</summary>
	/// <param name="key">The expected event.</param>
	/// <param name="value">Asserts the audit of the event.</param>
	public void Add(AuditEvent key, Action<Diagnostics.Auditing.Audit> value) => Add(new CallTraceState(key) { SimpleAssert = value });

	/// <summary>Expects <paramref name="key"/> next, on the node with this port.</summary>
	/// <param name="key">The expected event.</param>
	/// <param name="port">The port of the node.</param>
	public void Add(AuditEvent key, int port) => Add(new CallTraceState(key) { Port = port });

	/// <summary>Expects <paramref name="key"/> next.</summary>
	/// <param name="key">The expected event.</param>
	public void Add(AuditEvent key) => Add(new CallTraceState(key));

	/// <summary>Asserts on the node pool once the call is over.</summary>
	/// <param name="pool">Asserts the pool.</param>
	public void Add(Action<NodePool> pool) => AssertPoolAfterCall = pool;

	/// <summary>Expects <paramref name="key"/> next on the node with this port, and asserts on the response of the call.</summary>
	/// <param name="key">The expected event.</param>
	/// <param name="port">The port of the node.</param>
	/// <param name="assertResponse">Asserts the response.</param>
	public void Add(AuditEvent key, int port, Action<TransportResponse> assertResponse)
	{
		Add(new CallTraceState(key) { Port = port });
		AssertResponse = assertResponse;
	}
}

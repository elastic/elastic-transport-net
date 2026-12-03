// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using Elastic.Transport.Diagnostics.Auditing;

namespace Elastic.Transport.VirtualizedCluster.Audit;

/// <summary>One audit event a call is expected to produce, with optional assertions on it.</summary>
/// <param name="e">The expected event.</param>
public sealed class CallTraceState(AuditEvent e)
{
	/// <summary>An assertion on the audit that is given the reason to report when it fails.</summary>
	public Action<string, Transport.Diagnostics.Auditing.Audit> AssertWithBecause { get; set; }

	/// <summary>The expected event.</summary>
	public AuditEvent Event { get; private set; } = e;

	/// <summary>The port of the node the event is expected on, if it matters.</summary>
	public int? Port { get; set; }

	/// <summary>An assertion on the audit.</summary>
	public Action<Transport.Diagnostics.Auditing.Audit> SimpleAssert { get; set; }
}

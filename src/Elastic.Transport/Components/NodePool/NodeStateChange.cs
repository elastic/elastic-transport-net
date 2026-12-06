// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;

namespace Elastic.Transport;

/// <summary>What happened to a node's place in the rotation.</summary>
public enum NodeStateChangeKind
{
	/// <summary>A request or a ping failed and the node was taken out of rotation, or, if it was tried again and failed again, for longer.</summary>
	MarkedDead,

	/// <summary>A node that had been taken out of rotation answered, and is back in it.</summary>
	Recovered
}

/// <summary>
/// A node going out of the rotation or coming back to it, as reported to <see cref="ITransportConfiguration.OnNodeStateChanged"/>.
/// </summary>
public sealed class NodeStateChange
{
	internal NodeStateChange(Node node, NodeStateChangeKind kind, DateTimeOffset? deadUntil, int failedAttempts)
	{
		Node = node;
		Kind = kind;
		DeadUntil = deadUntil;
		FailedAttempts = failedAttempts;
	}

	/// <summary>The node. Its <see cref="Elastic.Transport.Node.Uri"/> says which one.</summary>
	public Node Node { get; }

	/// <summary>What happened to the node.</summary>
	public NodeStateChangeKind Kind { get; }

	/// <summary>For <see cref="NodeStateChangeKind.MarkedDead"/>, when the node is next tried again. Null for <see cref="NodeStateChangeKind.Recovered"/>.</summary>
	public DateTimeOffset? DeadUntil { get; }

	/// <summary>
	/// For <see cref="NodeStateChangeKind.MarkedDead"/>, how many failures in a row the node has now, which sets how long it stays out. For
	/// <see cref="NodeStateChangeKind.Recovered"/>, how many it had before it answered.
	/// </summary>
	public int FailedAttempts { get; }
}

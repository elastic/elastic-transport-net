// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Threading;
using Elastic.Transport.Diagnostics.Auditing;

namespace Elastic.Transport;

/// <summary>
/// A node pool is responsible for maintaining a read only collection of <see cref="Node"/>(s) under <see cref="Nodes"/>.
/// <para>
/// Unlike the name might suggest this component is not responsible for IO level pooling. For that we rely on <see cref="IRequestInvoker"/> abstracting away
/// the connection IO pooling.
/// </para>
/// <para>This interface signals the current connection strategy to <see cref="ITransport{TConfiguration}"/>.</para>
/// </summary>
public abstract class NodePool : IDisposable
{
	private bool _disposed;

	/// <summary>
	/// The last time that this instance was updated.
	/// </summary>
	public abstract DateTimeOffset? LastUpdate { get; protected set; }

	/// <inheritdoc cref="DateTimeProvider"/>>
	public DateTimeProvider DateTimeProvider { get; set; } = DefaultDateTimeProvider.Default;

	/// <summary>
	/// Returns the default maximum retries for the connection pool implementation.
	/// Most implementations default to number of nodes, note that this can be overridden
	/// in the connection settings.
	/// </summary>
	public abstract int MaxRetries { get; }

	/// <summary>
	/// Returns a read only view of all the nodes in the cluster, which might involve creating copies of nodes e.g
	/// if you are using <see cref="SniffingNodePool" />.
	/// If you do not need an isolated copy of the nodes, please read <see cref="CreateView" /> to completion.
	/// </summary>
	public abstract IReadOnlyCollection<Node> Nodes { get; }

	/// <summary>
	/// Whether a sniff is seen on startup.
	/// </summary>
	public bool SniffedOnStartup { get; private set; }

	/// <summary>
	/// Whether a sniff is seen on startup. The implementation is
	/// responsible for setting this in a thread safe fashion.
	/// </summary>
	public void MarkAsSniffed() => SniffedOnStartup = true;

	private int _sniffInFlight;

	/// <summary>
	/// Claims the right to sniff. Only one sniff per pool is in flight at a time: a pool that went stale, or a node that failed
	/// under many concurrent requests, would otherwise make every one of those requests sniff the cluster at once.
	/// A caller that gets <c>false</c> carries on with the nodes it has; the sniff that is running refreshes them for everyone.
	/// </summary>
	internal bool TryBeginSniff() => Interlocked.CompareExchange(ref _sniffInFlight, 1, 0) == 0;

	/// <summary>Gives the right to sniff back, whether the sniff succeeded or not.</summary>
	internal void EndSniff() => Volatile.Write(ref _sniffInFlight, 0);

	private long _staleSniffRetryAfterTicks;

	/// <summary>
	/// A failed sniff of a stale cluster does not make the cluster information any fresher, so without a pause the very next request
	/// sniffs again, and again: every request pays for a sniff that is failing, during the outage that is making it fail.
	/// </summary>
	internal bool StaleSniffBackedOff(DateTimeOffset now) => now.UtcTicks < Volatile.Read(ref _staleSniffRetryAfterTicks);

	/// <summary>Do not sniff a stale cluster again before <paramref name="until"/>.</summary>
	internal void BackOffStaleSniff(DateTimeOffset until) => Volatile.Write(ref _staleSniffRetryAfterTicks, until.UtcTicks);

	/// <summary>
	/// Whether pinging is supported.
	/// </summary>
	public abstract bool SupportsPinging { get; }

	/// <summary>
	/// Whether reseeding with new nodes is supported.
	/// </summary>
	public abstract bool SupportsReseeding { get; }

	/// <summary>
	/// Whether SSL/TLS is being used.
	/// </summary>
	public bool UsingSsl { get; protected set; }

	/// <summary>
	///
	/// </summary>
	public void Dispose()
	{
		Dispose(true);
		GC.SuppressFinalize(this);
	}

	/// <summary>
	///
	/// </summary>
	/// <param name="disposing"></param>
	protected virtual void Dispose(bool disposing)
	{
		if (!_disposed)
			_disposed = true;
	}

	/// <summary>
	/// Creates a view over the nodes, with changing starting positions, that wraps over on each call
	/// e.g Thread A might get 1,2,3,4,5 and thread B will get 2,3,4,5,1.
	/// if there are no live nodes yields a different dead node to try once
	/// </summary>
	public abstract IEnumerable<Node> CreateView(Auditor? auditor = null);

	/// <summary>
	/// Reseeds the nodes. The implementation is responsible for thread safety.
	/// </summary>
	public abstract void Reseed(IEnumerable<Node> nodes);
}

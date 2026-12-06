// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Threading;

namespace Elastic.Transport.Diagnostics;

/// <summary>
/// The metrics of the transport, for the questions <c>HttpClient</c> cannot answer because they sit above one HTTP attempt:
/// how a request fared across its retries and failovers, how often nodes are taken out of rotation, how many nodes are
/// usable, and how the cluster operations (ping, sniff) are doing. It deliberately has nothing for a single HTTP attempt
/// (duration, status, connections, DNS): those are <c>http.client.*</c> and <c>dns.*</c>, emitted by the runtime.
/// A test keeps it that way.
/// </summary>
internal static class TransportMetrics
{
	internal const string Success = "success";

	/// <summary>The outcome of a request that did not finish because its caller cancelled it: not a failure of the nodes, and not a success.</summary>
	internal const string Cancelled = "cancelled";

	private static readonly Meter Meter = new(OpenTelemetry.ElasticTransportMeterName, "1.0.0");

	/// <summary>Duration of a whole request, retries and failovers included, by how it ended.</summary>
	internal static readonly Histogram<double> RequestDuration = Meter.CreateHistogram<double>(
		"elastic.transport.request.duration",
		"s",
		"Duration of a request through the transport, including retries and failover to other nodes. 'outcome' is 'success' or the name of the PipelineFailure."
	);

	/// <summary>How many nodes a request needed: 1 is a request that did not have to be retried.</summary>
	internal static readonly Histogram<int> RequestAttempts = Meter.CreateHistogram<int>(
		"elastic.transport.request.attempts",
		"{attempt}",
		"Number of nodes attempted for a request. Pings and sniffs are not included, see elastic.transport.cluster.operations."
	);

	/// <summary>A node taken out of rotation.</summary>
	internal static readonly Counter<long> NodeDead = Meter.CreateCounter<long>(
		"elastic.transport.node.dead",
		"{node}",
		"Number of times a node was marked dead and taken out of rotation."
	);

	/// <summary>A node that was out of rotation, answered, and is back in it.</summary>
	internal static readonly Counter<long> NodeRecovered = Meter.CreateCounter<long>(
		"elastic.transport.node.recovered",
		"{node}",
		"Number of times a node that was out of rotation answered and was put back in rotation."
	);

	/// <summary>Pings and sniffs, which as HTTP requests are indistinguishable from API calls.</summary>
	internal static readonly Counter<long> ClusterOperations = Meter.CreateCounter<long>(
		"elastic.transport.cluster.operations",
		"{operation}",
		"Number of cluster operations: 'operation' is 'ping' or 'sniff', 'outcome' is 'success' or the name of the PipelineFailure."
	);

#pragma warning disable IDE0052, CA1823 // kept alive by the Meter, which owns it
	private static readonly ObservableGauge<int> Nodes = Meter.CreateObservableGauge(
		"elastic.transport.nodes",
		ObserveNodes,
		"{node}",
		"Number of nodes in the node pools of the transports of this process, by 'state': 'alive' or 'dead'."
	);
#pragma warning restore IDE0052, CA1823

	private static readonly object PoolsLock = new();
	private static readonly List<WeakReference<NodePool>> Pools = [];

	/// <summary>True when something listens to the request instruments, so a request has to be timed.</summary>
	internal static bool RecordingRequests => RequestDuration.Enabled || RequestAttempts.Enabled;

	/// <summary>Records a request that is over. <paramref name="startTimestamp"/> is from <see cref="Stopwatch.GetTimestamp"/>.</summary>
	internal static void RecordRequest(long startTimestamp, int attempts, string outcome)
	{
		var tags = new TagList { { "outcome", outcome } };
		if (RequestDuration.Enabled)
			RequestDuration.Record((Stopwatch.GetTimestamp() - startTimestamp) / (double)Stopwatch.Frequency, tags);
		if (RequestAttempts.Enabled)
			RequestAttempts.Record(attempts, tags);
	}

	/// <summary>Records a node taken out of rotation.</summary>
	internal static void RecordNodeDead(Node node)
	{
		if (!NodeDead.Enabled)
			return;

		var tags = new TagList { { SemanticConventions.ServerAddress, node.Uri.Host }, { SemanticConventions.ServerPort, node.Uri.Port } };
		NodeDead.Add(1, tags);
	}

	/// <summary>Records a node that came back into rotation.</summary>
	internal static void RecordNodeRecovered(Node node)
	{
		if (!NodeRecovered.Enabled)
			return;

		var tags = new TagList { { SemanticConventions.ServerAddress, node.Uri.Host }, { SemanticConventions.ServerPort, node.Uri.Port } };
		NodeRecovered.Add(1, tags);
	}

	/// <summary>Records a ping or a sniff that ran, and how it ended.</summary>
	internal static void RecordClusterOperation(string operation, string outcome)
	{
		if (!ClusterOperations.Enabled)
			return;

		var tags = new TagList { { "operation", operation }, { "outcome", outcome } };
		ClusterOperations.Add(1, tags);
	}

	/// <summary>
	/// Names how a request that did not succeed ended: <see cref="Cancelled"/> when the caller cancelled it, and otherwise
	/// <paramref name="failure"/>, the name of the <see cref="PipelineFailure"/>.
	/// </summary>
	internal static string OutcomeOf(string failure, CancellationToken cancellationToken) => cancellationToken.IsCancellationRequested ? Cancelled : failure;

	/// <summary>
	/// Names how an exception ended a request: <see cref="Cancelled"/> when the caller cancelled it, otherwise the
	/// <see cref="PipelineFailure"/> it carries, or unexpected.
	/// </summary>
	internal static string OutcomeOf(Exception exception, CancellationToken cancellationToken) =>
		cancellationToken.IsCancellationRequested && IsCancellation(exception)
			? Cancelled
			: exception switch
			{
				TransportException { FailureReason: { } reason } => reason.ToStringFast(),
				PipelineException pipelineException => pipelineException.FailureReason.ToStringFast(),
				_ => PipelineFailure.Unexpected.ToStringFast()
			};

	private static bool IsCancellation(Exception? exception)
	{
		for (; exception is not null; exception = exception.InnerException)
		{
			if (exception is OperationCanceledException)
				return true;
		}

		return false;
	}

	/// <summary>
	/// Has the gauge of the nodes follow this pool. Held weakly, so a transport that is dropped takes its nodes out of the
	/// measurement, and a pool shared by several transports is counted once.
	/// </summary>
	internal static void Track(NodePool pool)
	{
		lock (PoolsLock)
		{
			_ = Pools.RemoveAll(p => !p.TryGetTarget(out _));
			foreach (var tracked in Pools)
			{
				if (tracked.TryGetTarget(out var existing) && ReferenceEquals(existing, pool))
					return;
			}
			Pools.Add(new WeakReference<NodePool>(pool));
		}
	}

	private static IEnumerable<Measurement<int>> ObserveNodes()
	{
		int alive = 0, dead = 0;
		lock (PoolsLock)
		{
			_ = Pools.RemoveAll(p => !p.TryGetTarget(out _));
			foreach (var tracked in Pools)
			{
				if (!tracked.TryGetTarget(out var pool))
					continue;
				foreach (var node in pool.Nodes)
				{
					if (node.IsAlive)
						alive++;
					else
						dead++;
				}
			}
		}

		return [
			new Measurement<int>(alive, new KeyValuePair<string, object?>("state", "alive")),
			new Measurement<int>(dead, new KeyValuePair<string, object?>("state", "dead"))
		];
	}
}

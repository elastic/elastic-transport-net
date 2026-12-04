// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Rules;

namespace Elastic.Transport.Journeys;

/// <summary>
/// The in-memory clusters of the journeys, one per <c>http/*.http</c> file, chosen by the name of the file. Each is
/// deterministic: the same requests give the same responses and the same audit trail on every run.
/// </summary>
public static class Scenarios
{
	private static readonly object ClusterInfo = new
	{
		name = "node-1",
		cluster_name = "journeys",
		version = new { number = "8.7.0", build_flavor = "default" },
		tagline = "You Know, for Search"
	};

	private static readonly object Order = new { _index = "orders", _id = "1", found = true, _source = new { item = "pencil", quantity = 3 } };

	public static ITransport For(string name) => name switch
	{
		// one healthy node
		"success" =>
			Virtual
				.Elasticsearch
				.Bootstrap(1)
				.ClientCalls(
					r => r
						.OnPath("/orders/_search")
						.SucceedAlways()
						.ReturnResponse(new { took = 1, hits = new { total = new { value = 1 }, hits = new[] { Order } } })
				)
				.ClientCalls(r => r.OnPath("/orders/_doc/404").FailAlways(404).ReturnResponse(new { _index = "orders", _id = "404", found = false }))
				.ClientCalls(r => r.SucceedAlways().ReturnResponse(ClusterInfo))
				.StaticNodePool()
				.Settings(s => s.DisablePing())
				.RequestHandler,

		// the first node answers 503, the transport tries the next one
		"failover" =>
			Virtual
				.Elasticsearch
				.Bootstrap(3)
				.ClientCalls(r => r.OnPort(9200).FailAlways(503).ReturnResponse(new { error = "node 9200 is unavailable" }))
				.ClientCalls(r => r.OnPort(9201).SucceedAlways().ReturnResponse(Order))
				.StaticNodePool()
				.Settings(s => s.DisablePing())
				.RequestHandler,

		// every node answers 503, the transport gives up with the last answer
		"all-nodes-fail" =>
			Virtual
				.Elasticsearch
				.Bootstrap(3)
				.ClientCalls(r => r.FailAlways(503).ReturnResponse(new { error = "unavailable" }))
				.StaticNodePool()
				.Settings(s => s.DisablePing())
				.RequestHandler,

		// the first request finds the nodes of the cluster, on a pool that sniffs on startup
		"sniff" =>
			Virtual
				.Elasticsearch
				.Bootstrap(2)
				.Sniff(s => s.SucceedAlways())
				.ClientCalls(r => r.SucceedAlways().ReturnResponse(ClusterInfo))
				.SniffingNodePool()
				.Settings(s => s.DisablePing().SniffOnStartup())
				.RequestHandler,

		// whatever the request, a successful answer that has what the real journeys look for
		"real-files" =>
			Virtual
				.Elasticsearch
				.Bootstrap(1)
				.ClientCalls(
					r => r.SucceedAlways().ReturnResponse(new
					{
						acknowledged = true,
						result = "created",
						version = new { number = "8.7.0" },
						hits = new { total = new { value = 1 } }
					})
				)
				.StaticNodePool()
				.Settings(s => s.DisablePing())
				.RequestHandler,

		_ => throw new ArgumentException($"There is no in-memory scenario for '{name}'", nameof(name))
	};
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;

namespace Elastic.Transport.HttpBenchmarks;

/// <summary>
/// Samples what the process allocates by type, from the runtime's allocation ticks (one about every 100 KB). It is a sample: with a few KB
/// per request the types that tick are a guide, not an exact split, and differences of a few hundred bytes between two runs are noise.
/// </summary>
internal sealed class AllocationSampler : EventListener
{
	private readonly ConcurrentDictionary<string, long> _bytesByType = new();

	protected override void OnEventSourceCreated(EventSource source)
	{
		if (source.Name == "Microsoft-Windows-DotNETRuntime")
			EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1);
	}

	protected override void OnEventWritten(EventWrittenEventArgs e)
	{
		if (e.EventName is null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload is null || e.PayloadNames is null)
			return;

		var type = e.Payload[e.PayloadNames.IndexOf("TypeName")] as string ?? "?";
		var amount = Convert.ToInt64(e.Payload[e.PayloadNames.IndexOf("AllocationAmount64")]);
		_ = _bytesByType.AddOrUpdate(type, amount, (_, total) => total + amount);
	}

	public IReadOnlyList<(string Type, long Bytes)> Top(int count) =>
		_bytesByType.OrderByDescending(kv => kv.Value).Take(count).Select(kv => (kv.Key, kv.Value)).ToList();
}

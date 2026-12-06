// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.Diagnostics;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Components;
using Elastic.Transport.VirtualizedCluster.Rules;

namespace Elastic.Transport.Tests;

/// <summary>
/// The metrics of the transport: what sits above one HTTP attempt. Each one is checked on a cluster that fails over, retries
/// and loses nodes (the VirtualizedCluster), and on an invoker that is not HttpClient at all. The meter is process-wide, so
/// the tests that listen to it do not run alongside any others.
/// </summary>
[NotInParallel]
public sealed class MetricsTests
{
	private const string Duration = "elastic.transport.request.duration";
	private const string Attempts = "elastic.transport.request.attempts";
	private const string NodeDead = "elastic.transport.node.dead";
	private const string NodeRecovered = "elastic.transport.node.recovered";
	private const string Nodes = "elastic.transport.nodes";
	private const string ClusterOperations = "elastic.transport.cluster.operations";

	private sealed record Measured(string Instrument, double Value, Dictionary<string, object> Tags);

	/// <summary>Listens to the meter of the transport and keeps what it is told.</summary>
	private sealed class Capture : IDisposable
	{
		private readonly MeterListener _listener = new();
		private readonly object _gate = new();
		public List<Measured> Measurements { get; } = [];
		public List<Instrument> Instruments { get; } = [];

		public Capture()
		{
			// The meter is created with the first transport, and a listener is told about instruments that exist already when it starts.
			_listener.InstrumentPublished = (instrument, listener) =>
			{
				if (instrument.Meter.Name != OpenTelemetry.ElasticTransportMeterName)
					return;
				lock (_gate)
					Instruments.Add(instrument);
				listener.EnableMeasurementEvents(instrument);
			};
			_listener.SetMeasurementEventCallback<double>((i, v, t, _) => Add(i, v, t));
			_listener.SetMeasurementEventCallback<int>((i, v, t, _) => Add(i, v, t));
			_listener.SetMeasurementEventCallback<long>((i, v, t, _) => Add(i, v, t));
			_listener.Start();
		}

		private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object>> tags)
		{
			var copy = tags.ToArray().ToDictionary(t => t.Key, t => t.Value);
			lock (_gate)
				Measurements.Add(new Measured(instrument.Name, value, copy));
		}

		public void Observe() => _listener.RecordObservableInstruments();

		public IReadOnlyList<Measured> Of(string instrument)
		{
			lock (_gate)
				return Measurements.Where(m => m.Instrument == instrument).ToList();
		}

		public void Dispose() => _listener.Dispose();
	}

	private static string Tag(Measured m, string key) => m.Tags.TryGetValue(key, out var v) ? v?.ToString() : null;

	// Nodes that nothing else in the test run uses.
	private static VirtualCluster Cluster(int nodes) => Virtual.Elasticsearch.Bootstrap(nodes);

	[Test]
	public void TheMeterHasTheFiveInstrumentsAndNoneOfHttpClients()
	{
		// make sure the meter exists
		_ = new DistributedTransport(new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker()));
		using var capture = new Capture();

		var names = capture.Instruments.Select(i => i.Name).ToList();

		names.Should().BeEquivalentTo(Duration, Attempts, NodeDead, NodeRecovered, Nodes, ClusterOperations);
		names.Should().NotContain(
			n => n.StartsWith("http.client.", StringComparison.Ordinal) || n.StartsWith("dns.", StringComparison.Ordinal),
			"HttpClient and the resolver already emit those, per HTTP attempt"
		);
		capture.Instruments.Should().OnlyContain(i => !string.IsNullOrEmpty(i.Description) && !string.IsNullOrEmpty(i.Unit));
	}

	[Test]
	public void ARequestThatFailsOverIsOneRequestWithTwoAttemptsAndOneDeadNode()
	{
		var cluster = Cluster(3)
			.ClientCalls(r => r.OnPort(9200).FailAlways())
			.ClientCalls(r => r.OnPort(9201).SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisablePing());
		using var capture = new Capture();

		var response = cluster.ClientCall();

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		var duration = capture.Of(Duration).Should().ContainSingle().Which;
		Tag(duration, "outcome").Should().Be("success");
		duration.Value.Should().BeGreaterThan(0);
		var attempts = capture.Of(Attempts).Should().ContainSingle().Which;
		attempts.Value.Should().Be(2);
		Tag(attempts, "outcome").Should().Be("success");
		var dead = capture.Of(NodeDead).Should().ContainSingle().Which;
		dead.Value.Should().Be(1);
		Tag(dead, "server.port").Should().Be("9200");
		dead.Tags.Should().ContainKey("server.address");
	}

	[Test]
	public void ANodeThatComesBackIsCountedOnceAsRecoveredAndAHealthyNodeNever()
	{
		var cluster = Cluster(2)
			.ClientCalls(r => r.OnPort(9200).Fails(TimesHelper.Once))
			.ClientCalls(r => r.SucceedAlways())
			.Ping(p => p.SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisableAuditTrail());
		using var capture = new Capture();

		// healthy nodes answering are not news
		for (var i = 0; i < 4 && capture.Of(NodeDead).Count == 0; i++)
			_ = cluster.ClientCall();
		capture.Of(NodeDead).Should().ContainSingle();
		capture.Of(NodeRecovered).Should().BeEmpty();

		// the dead node's time passes and it answers its ping and a request
		cluster.ChangeTime(d => d.AddMinutes(20));
		for (var i = 0; i < 4 && capture.Of(NodeRecovered).Count == 0; i++)
			_ = cluster.ClientCall();
		for (var i = 0; i < 4; i++)
			_ = cluster.ClientCall();

		var recovered = capture.Of(NodeRecovered).Should().ContainSingle().Which;
		recovered.Value.Should().Be(1);
		Tag(recovered, "server.port").Should().Be("9200");
		recovered.Tags.Should().ContainKey("server.address");
	}

	[Test]
	public async Task TheAsyncPathRecordsTheSame()
	{
		var cluster = Cluster(3)
			.ClientCalls(r => r.OnPort(9200).FailAlways())
			.ClientCalls(r => r.OnPort(9201).SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisablePing());
		using var capture = new Capture();

		_ = await cluster.ClientCallAsync();

		Tag(capture.Of(Duration).Should().ContainSingle().Which, "outcome").Should().Be("success");
		capture.Of(Attempts).Should().ContainSingle().Which.Value.Should().Be(2);
		Tag(capture.Of(NodeDead).Should().ContainSingle().Which, "server.port").Should().Be("9200");
	}

	[Test]
	public void ARequestThatRunsOutOfNodesIsRecordedWithTheNameOfWhyItFailed()
	{
		var cluster = Cluster(3).ClientCalls(r => r.FailAlways()).StaticNodePool().Settings(s => s.DisablePing());
		cluster.ClientThrows(true);
		using var capture = new Capture();

		var thrown = new Action(() => cluster.ClientCall()).Should().Throw<TransportException>().Which;

		var reason = thrown.FailureReason.ToString();
		reason.Should().NotBeNullOrEmpty();
		Tag(capture.Of(Duration).Should().ContainSingle().Which, "outcome").Should().Be(reason);
		capture.Of(Attempts).Should().ContainSingle().Which.Value.Should().Be(3);
		capture.Of(NodeDead).Should().HaveCount(3);
	}

	[Test]
	public void AFailureThatIsReturnedInsteadOfThrownIsStillAFailure()
	{
		var cluster = Cluster(2).ClientCalls(r => r.FailAlways()).StaticNodePool().Settings(s => s.DisablePing().ThrowExceptions(false));
		using var capture = new Capture();

		var response = cluster.ClientCall();

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
		Tag(capture.Of(Duration).Should().ContainSingle().Which, "outcome").Should().NotBe("success");
	}

	[Test]
	[Arguments(false)]
	[Arguments(true)]
	public async Task ARequestCancelledByItsCallerIsCancelledAndNotAFailureOfTheNodes(bool throwExceptions)
	{
		var pool = new StaticNodePool(Enumerable.Range(0, 2).Select(i => new Uri($"http://127.0.0.1:{9200 + i}")), randomize: false);
		using var source = new System.Threading.CancellationTokenSource();
		var transport = new DistributedTransport(
			new TransportConfiguration(pool, new CancellationNodeHealthTests.CancelledByTheCaller(source, "call")) { DisablePings = true, ThrowExceptions = throwExceptions }
		);
		using var capture = new Capture();

		var call = () => transport.RequestAsync<VoidResponse>(new EndpointPath(HttpMethod.GET, "/"), null, null, null, source.Token);
		if (throwExceptions)
			_ = await call.Should().ThrowAsync<TransportException>();
		else
			(await call()).ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();

		Tag(capture.Of(Duration).Should().ContainSingle().Which, "outcome").Should().Be("cancelled");
		Tag(capture.Of(Attempts).Should().ContainSingle().Which, "outcome").Should().Be("cancelled");
		capture.Of(NodeDead).Should().BeEmpty();
	}

	[Test]
	public void PingsAndSniffsAreCountedWithTheirOutcome()
	{
		var cluster = Cluster(3)
			.Ping(p => p.SucceedAlways())
			.Sniff(s => s.SucceedAlways())
			.ClientCalls(r => r.SucceedAlways())
			.SniffingNodePool()
			.Settings(s => s.SniffOnStartup());
		using var capture = new Capture();

		_ = cluster.ClientCall();

		var operations = capture.Of(ClusterOperations);
		operations.Should().Contain(m => Tag(m, "operation") == "sniff" && Tag(m, "outcome") == "success");
		operations.Should().Contain(m => Tag(m, "operation") == "ping" && Tag(m, "outcome") == "success");
	}

	[Test]
	public void AFailedPingIsCountedAsOne()
	{
		var cluster = Cluster(3)
			.Ping(p => p.OnPort(9200).FailAlways())
			.Ping(p => p.SucceedAlways())
			.ClientCalls(r => r.SucceedAlways())
			.StaticNodePool()
			.AllDefaults();
		using var capture = new Capture();

		_ = cluster.ClientCall();

		capture.Of(ClusterOperations).Should().Contain(m => Tag(m, "operation") == "ping" && Tag(m, "outcome") == "PingFailure");
	}

	[Test]
	public void AFailedSniffIsCounted()
	{
		var cluster = Cluster(3)
			.Sniff(s => s.FailAlways())
			.ClientCalls(r => r.SucceedAlways())
			.SniffingNodePool()
			.Settings(s => s.DisablePing().SniffOnStartup());
		using var capture = new Capture();

		_ = new Action(() => cluster.ClientCall()).Should().Throw<Exception>();

		capture.Of(ClusterOperations).Should().Contain(m => Tag(m, "operation") == "sniff" && Tag(m, "outcome") == "SniffFailure");
	}

	[Test]
	public void TheNodesGaugeCountsAliveAndDeadNodesOfThePoolsInUse()
	{
		GC.Collect();
		GC.WaitForPendingFinalizers();
		using var capture = new Capture();

		(double Alive, double Dead) Read()
		{
			capture.Measurements.Clear();
			capture.Observe();
			var nodes = capture.Of(Nodes);
			return (nodes.Single(m => Tag(m, "state") == "alive").Value, nodes.Single(m => Tag(m, "state") == "dead").Value);
		}

		var before = Read();
		var cluster = Cluster(3)
			.ClientCalls(r => r.OnPort(9200).FailAlways())
			.ClientCalls(r => r.SucceedAlways())
			.StaticNodePool()
			.Settings(s => s.DisablePing());
		var allAlive = Read();
		_ = cluster.ClientCall();
		var oneDead = Read();

		(allAlive.Alive - before.Alive).Should().Be(3);
		(allAlive.Dead - before.Dead).Should().Be(0);
		(oneDead.Alive - before.Alive).Should().Be(2);
		(oneDead.Dead - before.Dead).Should().Be(1);
		GC.KeepAlive(cluster);
	}

	[Test]
	public void ItDoesNotNeedHttpClient()
	{
		var transport = new DistributedTransport(
			new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker())
		);
		using var capture = new Capture();

		var response = transport.Get<StringResponse>("/");

		response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
		Tag(capture.Of(Duration).Should().ContainSingle().Which, "outcome").Should().Be("success");
		capture.Of(Attempts).Should().ContainSingle().Which.Value.Should().Be(1);
		capture.Of(NodeDead).Should().BeEmpty();
	}

	[Test]
	public void NothingIsRecordedWithoutAListener()
	{
		var transport = new DistributedTransport(
			new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker())
		);

		TransportMetrics.RecordingRequests.Should().BeFalse("no listener is subscribed to the meter");
		_ = transport.Get<StringResponse>("/").ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}
}

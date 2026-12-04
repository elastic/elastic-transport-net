// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CsCheck;
using Elastic.Transport.Products.Elasticsearch;
using Elastic.Transport.VirtualizedCluster.Providers;

namespace Elastic.Transport.Properties.Tests;

/// <summary>The node pools a request can run against.</summary>
public enum PoolKind
{
	Single,
	Static,
	Sticky,
	Sniffing,
	StickySniffing
}

/// <summary>What a node answers to the request itself.</summary>
public enum Answer
{
	/// <summary>200.</summary>
	Ok,
	/// <summary>503: a bad response, so the walk moves on.</summary>
	ServerError,
	/// <summary>No answer at all: the connection fails.</summary>
	Down,
	/// <summary>401: wrong credentials, which another node cannot fix.</summary>
	Unauthorized,
	/// <summary>The first call hits a pooled connection that was closed behind our back; the next call is fine.</summary>
	StaleOnce,
	/// <summary>502: retried on the next node, like a 503.</summary>
	BadGateway,
	/// <summary>504: retried on the next node, like a 503.</summary>
	GatewayTimeout,
	/// <summary>500: a known error. The node answered, so it is up, and no other node is asked.</summary>
	InternalError,
	/// <summary>400: a known error, as a 500.</summary>
	BadRequest,
	/// <summary>200 that is not the content type that was asked for: not a usable answer, so the walk moves on.</summary>
	WrongContentType
}

/// <summary>What a node answers to a ping or a sniff.</summary>
public enum Probe
{
	Ok,
	Fail,
	Unauthorized
}

public enum CallKind
{
	Ping,
	Call,
	Sniff
}

/// <summary>One call the transport made to a node.</summary>
public readonly record struct Call(int Port, CallKind Kind)
{
	public override string ToString() => $"{Kind}@{Port}";
}

/// <summary>
/// A request, and the cluster it runs against, in every dimension that decides what the transport does: the pool, what each node
/// answers (to the request, to a ping, to a sniff), the per-request overrides, how long calls take, and when the caller gives up.
/// Node i listens on port 9200 + i.
/// </summary>
public sealed record RequestScenario(
	PoolKind Pool,
	Answer[] Answers,
	Probe[] Pings,
	Probe[] Sniffs,
	int[] SniffResult,
	bool PingEnabled,
	bool SniffOnStartup,
	bool SniffOnFault,
	bool StaleBefore,
	int? MaxRetries,
	int? ForceNode,
	bool Allow503,
	int[] LatencySeconds,
	int MaxRetryTimeoutSeconds,
	int? CancelAtCall,
	bool RequestDisablesPing = false,
	bool RequestDisablesSniff = false
)
{
	public const int BasePort = 9200;
	public int Nodes => Answers.Length;
	public bool Reseeds => Pool is PoolKind.Sniffing or PoolKind.StickySniffing;

	/// <summary>Pings happen: the transport pings, and the request does not turn that off.</summary>
	public bool PingsAllowed => PingEnabled && !RequestDisablesPing;

	/// <summary>Sniffs happen: the pool reseeds, and the request does not turn sniffing off.</summary>
	public bool SniffsAllowed => Reseeds && !RequestDisablesSniff;
	public bool Sticky => Pool is PoolKind.Sticky or PoolKind.StickySniffing;

	public override string ToString() =>
		$"{Pool} nodes=[{string.Join(",", Answers.Select((a, i) => $"{a}/ping:{Pings[i]}/sniff:{Sniffs[i]}/{LatencySeconds[i]}s"))}] " +
			$"ping={PingEnabled} sniffStartup={SniffOnStartup} sniffFault={SniffOnFault} stale={StaleBefore} sniffResult=[{string.Join(",", SniffResult)}] " +
			$"maxRetries={MaxRetries?.ToString() ?? "default"} force={ForceNode?.ToString() ?? "-"} allow503={Allow503} timeout={MaxRetryTimeoutSeconds}s cancelAt={CancelAtCall?.ToString() ?? "-"} " +
			$"requestDisables=[{(RequestDisablesPing ? "ping" : "")}{(RequestDisablesSniff ? " sniff" : "")}]";

	private static readonly Gen<Answer> AnAnswer = Gen.Frequency(
		(6, Gen.Const(Answer.Ok)),
		(3, Gen.Const(Answer.ServerError)),
		(3, Gen.Const(Answer.Down)),
		(1, Gen.Const(Answer.Unauthorized)),
		(1, Gen.Const(Answer.StaleOnce)),
		(1, Gen.Const(Answer.BadGateway)),
		(1, Gen.Const(Answer.GatewayTimeout)),
		(1, Gen.Const(Answer.InternalError)),
		(1, Gen.Const(Answer.BadRequest)),
		(1, Gen.Const(Answer.WrongContentType))
	);
	private static readonly Gen<Probe> AProbe = Gen.Frequency((6, Gen.Const(Probe.Ok)), (3, Gen.Const(Probe.Fail)), (1, Gen.Const(Probe.Unauthorized)));

	/// <summary>Which dimensions vary. A dimension that is off stays at its plain value.</summary>
	[Flags]
	public enum Axes
	{
		None = 0,
		Pools = 1,
		Overrides = 2,
		Timing = 4,
		Ping = 8,
		Sniff = 16,
		Cancel = 32,
		All = Pools | Overrides | Timing | Ping | Sniff | Cancel
	}

	public static Gen<RequestScenario> Generator(Axes axes) => from pool in axes.HasFlag(Axes.Pools) ? Gen.Enum<PoolKind>() : Gen.Const(PoolKind.Static)
															   from nodes in pool == PoolKind.Single ? Gen.Const(1) : Gen.Int[2, 6]
															   from answers in AnAnswer.Array[nodes]
															   from pings in AProbe.Array[nodes]
															   from sniffs in AProbe.Array[nodes]
															   from sniffResult in Gen.Int[0, nodes - 1].Array[0, nodes].Select(a => a.Distinct().ToArray())
															   from pingEnabled in axes.HasFlag(Axes.Ping) ? Gen.Bool : Gen.Const(false)
															   from reseeds in Gen.Const(pool is PoolKind.Sniffing or PoolKind.StickySniffing)
															   from sniffStartup in axes.HasFlag(Axes.Sniff) && reseeds ? Gen.Bool : Gen.Const(false)
															   from sniffFault in axes.HasFlag(Axes.Sniff) && reseeds ? Gen.Bool : Gen.Const(false)
															   from stale in axes.HasFlag(Axes.Sniff) && reseeds ? Gen.Bool : Gen.Const(false)
															   from maxRetries in axes.HasFlag(Axes.Overrides) ? Gen.Int[-1, 8] : Gen.Int[-1, -1]
															   from force in axes.HasFlag(Axes.Overrides)
		? Gen.Frequency((3, Gen.Const(-1)), (1, Gen.Int[0, nodes - 1]))
		: Gen.Const(-1)
															   from allow503 in axes.HasFlag(Axes.Overrides) ? Gen.Bool : Gen.Const(false)
															   from latency in axes.HasFlag(Axes.Timing)
		? Gen.Int[0, 4].Array[nodes]
		: Gen.Const(0).Array[nodes]
															   from timeout in axes.HasFlag(Axes.Timing) ? Gen.Int[3, 12] : Gen.Const(60)
															   from disablesPing in axes.HasFlag(Axes.Overrides) && axes.HasFlag(Axes.Ping) ? Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))) : Gen.Const(false)
															   from disablesSniff in axes.HasFlag(Axes.Overrides) && axes.HasFlag(Axes.Sniff) ? Gen.Frequency((3, Gen.Const(false)), (1, Gen.Const(true))) : Gen.Const(false)
															   from cancel in axes.HasFlag(Axes.Cancel)
		? Gen.Frequency((3, Gen.Const(-1)), (1, Gen.Int[1, 6]))
		: Gen.Const(-1)
															   select new RequestScenario(
		pool,
		answers,
		pings,
		sniffs,
		sniffResult,
		pingEnabled,
		sniffStartup,
		sniffFault,
		stale,
		maxRetries < 0 ? null : maxRetries,
		force < 0 ? null : force,
		allow503,
		latency,
		timeout,
		cancel < 0 ? null : cancel,
		disablesPing,
		disablesSniff
	);
}

/// <summary>What the transport did for a <see cref="RequestScenario"/>, as far as anyone outside can see it.</summary>
public sealed record Outcome(
	IReadOnlyList<Call> Calls,
	bool Success,
	string? Thrown,
	IReadOnlyList<int> DeadPorts,
	IReadOnlyList<int> PoolPorts,
	string? Debug = null,
	/// <summary>How the request ended, when it is run to throw: the reason of the exception the transport made for it (see <see cref="PipelineFailure"/>).</summary>
	string? Failure = null,
	/// <summary>What the audit trail says of each call (ping, call, sniff), in order, when the request has one.</summary>
	IReadOnlyList<(int Port, Elastic.Transport.Diagnostics.Auditing.AuditEvent Event)>? Audited = null,
	/// <summary>What the audit trail should say of each call: what the cluster answered to it.</summary>
	IReadOnlyList<(int Port, Elastic.Transport.Diagnostics.Auditing.AuditEvent Event)>? ExpectedAudit = null
)
{
	public override string ToString() =>
		$"calls=[{string.Join(" ", Calls)}] success={Success} thrown={Thrown ?? "-"} dead=[{string.Join(",", DeadPorts)}] pool=[{string.Join(",", PoolPorts)}]";
}

/// <summary>The scripted cluster: answers every call as the scenario says, records it, and moves the clock.</summary>
internal sealed class ScriptedInvoker(RequestScenario first, TestableDateTimeProvider clock, CancellationTokenSource cancel) : IRequestInvoker
{
	/// <summary>What the cluster answers now: a sequence of requests changes it between them.</summary>
	public RequestScenario Current { get; set; } = first;

	private readonly InMemoryRequestInvoker Plain = new();
	private readonly bool[] _staleSpent = new bool[first.Nodes];
	private int _calls;

	public List<Call> Calls { get; } = [];

	/// <summary>What the audit trail should say of each call, from what this cluster answered to it.</summary>
	public List<(int Port, Elastic.Transport.Diagnostics.Auditing.AuditEvent Event)> Expected { get; } = [];

	/// <summary>A new request: its calls are counted from the start.</summary>
	public void Begin()
	{
		Calls.Clear();
		Expected.Clear();
		_calls = 0;
	}

	public ResponseFactory ResponseFactory => Plain.ResponseFactory;

	public TResponse Request<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData
	) where TResponse : TransportResponse, new() => Respond<TResponse>(endpoint, boundConfiguration, postData, default);

	public Task<TResponse> RequestAsync<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		CancellationToken cancellationToken
	) where TResponse : TransportResponse, new() => Task.FromResult(Respond<TResponse>(endpoint, boundConfiguration, postData, cancellationToken));

	private TResponse Respond<TResponse>(
		Endpoint endpoint,
		BoundConfiguration bound,
		PostData? postData,
		CancellationToken token
	) where TResponse : TransportResponse, new()
	{
		var port = endpoint.Node.Uri.Port;
		var node = port - RequestScenario.BasePort;
		var kind = endpoint.Path.PathAndQuery.Contains("_nodes") ? CallKind.Sniff : endpoint.Method == HttpMethod.HEAD ? CallKind.Ping : CallKind.Call;
		Calls.Add(new Call(port, kind));

		if (Current.CancelAtCall == ++_calls)
		{
			cancel.Cancel();
			throw new OperationCanceledException(cancel.Token);
		}

		if (kind == CallKind.Call)
			clock.ChangeTime(t => t.AddSeconds(Current.LatencySeconds[node]));

		var (status, exception, body) = kind switch
		{
			CallKind.Ping =>
				Of(Current.Pings[node] switch
				{
					Probe.Ok => 200,
					Probe.Unauthorized => 401,
					_ => -1
				}),
			CallKind.Sniff =>
				Of(
					Current.Sniffs[node] switch
					{
						Probe.Ok => 200,
						Probe.Unauthorized => 401,
						_ => -1
					},
					SniffBody()
				),
			_ => Current.Answers[node] switch
			{
				Answer.Ok => Of(200),
				Answer.ServerError => Of(503),
				Answer.BadGateway => Of(502),
				Answer.GatewayTimeout => Of(504),
				Answer.InternalError => Of(500),
				Answer.BadRequest => Of(400),
				Answer.WrongContentType => Of(200),
				Answer.Unauthorized => Of(401),
				Answer.Down => Of(-1),
				_ when !_staleSpent[node] => StaleFirst(node),
				_ => Of(200)
			}
		};

		var ok = status is { } code && (code is >= 200 and < 300 || (kind == CallKind.Call && Current.Allow503 && code == 503));
		var rightType = !(kind == CallKind.Call && Current.Answers[node] == Answer.WrongContentType);
		var judged = kind switch
		{
			CallKind.Ping => ok ? Elastic.Transport.Diagnostics.Auditing.AuditEvent.PingSuccess : Elastic.Transport.Diagnostics.Auditing.AuditEvent.PingFailure,
			CallKind.Sniff => ok ? Elastic.Transport.Diagnostics.Auditing.AuditEvent.SniffSuccess : Elastic.Transport.Diagnostics.Auditing.AuditEvent.SniffFailure,
			_ when status is null => Elastic.Transport.Diagnostics.Auditing.AuditEvent.BadRequest,
			_ when ok && rightType => Elastic.Transport.Diagnostics.Auditing.AuditEvent.HealthyResponse,
			_ => Elastic.Transport.Diagnostics.Auditing.AuditEvent.BadResponse
		};
		Expected.Add((port, judged));

		using var stream = new System.IO.MemoryStream(body);
		return Plain.ResponseFactory.Create<TResponse>(
			endpoint,
			bound,
			postData,
			exception,
			status,
			new Dictionary<string, IEnumerable<string>> { ["X-Elastic-Product"] = ["Elasticsearch"] },
			stream,
			kind == CallKind.Call && Current.Answers[node] == Answer.WrongContentType ? "text/plain" : "application/json",
			body.Length,
			null,
			null
		);
	}

	private (int? Status, Exception? Exception, byte[] Body) StaleFirst(int node)
	{
		_staleSpent[node] = true;
		return (null, new HttpRequestException("Received an invalid status line: 'x'"), []);
	}

	private static (int? Status, Exception? Exception, byte[] Body) Of(int status, byte[]? body = null) =>
		status < 0 ? (null, new HttpRequestException("connection refused"), []) : (status, null, body ?? Encoding.UTF8.GetBytes("{}"));

	private byte[] SniffBody() =>
		Encoding.UTF8.GetBytes(
			"{\"cluster_name\":\"c\",\"nodes\":{" + string.Join(
				",",
				Current.SniffResult.Select(
					i =>
						$"\"n{i}\":{{\"name\":\"n{i}\",\"roles\":[\"master\",\"data\"],\"http\":{{\"publish_address\":\"127.0.0.1:{RequestScenario.BasePort + i}\"}},\"settings\":{{}}}}"
				)
			) + "}}"
		);

	public void Dispose()
	{ }
}

public static class ScenarioRunner
{
	private static IReadOnlyList<(int, Elastic.Transport.Diagnostics.Auditing.AuditEvent)> CallsOf(IEnumerable<Elastic.Transport.Diagnostics.Auditing.Audit>? trail) =>
		(trail ?? []).Where(a => a.Event is Elastic.Transport.Diagnostics.Auditing.AuditEvent.PingSuccess or Elastic.Transport.Diagnostics.Auditing.AuditEvent.PingFailure
			or Elastic.Transport.Diagnostics.Auditing.AuditEvent.SniffSuccess or Elastic.Transport.Diagnostics.Auditing.AuditEvent.SniffFailure
			or Elastic.Transport.Diagnostics.Auditing.AuditEvent.HealthyResponse or Elastic.Transport.Diagnostics.Auditing.AuditEvent.BadResponse or Elastic.Transport.Diagnostics.Auditing.AuditEvent.BadRequest)
			.Select(a => (a.Node?.Uri.Port ?? -1, a.Event)).ToList();

	public static Outcome Run(RequestScenario s, bool isAsync, bool throwExceptions = false)
	{
		var clock = new TestableDateTimeProvider();
		using var cancel = new CancellationTokenSource();
		var invoker = new ScriptedInvoker(s, clock, cancel);
		var uris = Enumerable.Range(0, s.Nodes).Select(i => new Uri($"http://127.0.0.1:{RequestScenario.BasePort + i}")).ToArray();

		NodePool pool = s.Pool switch
		{
			PoolKind.Single => new SingleNodePool(uris[0]),
			PoolKind.Static => new StaticNodePool(uris, randomize: false),
			PoolKind.Sticky => new StickyNodePool(uris),
			PoolKind.Sniffing => new SniffingNodePool(uris, randomize: false),
			_ => new StickySniffingNodePool(uris)
		};
		pool.DateTimeProvider = clock;

		using var config = new TransportConfiguration(
			pool,
			invoker,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{
			DisablePings = !s.PingEnabled,
			SniffsOnStartup = s.SniffOnStartup,
			SniffsOnConnectionFault = s.SniffOnFault,
			SniffInformationLifeSpan = TimeSpan.FromHours(1),
			ThrowExceptions = throwExceptions,
			MaxRetryTimeout = TimeSpan.FromSeconds(s.MaxRetryTimeoutSeconds),
			RequestTimeout = TimeSpan.FromSeconds(s.MaxRetryTimeoutSeconds),
		};
		var transport = new DistributedTransport(config);
		if (s.StaleBefore)
			clock.ChangeTime(t => t.AddHours(2));

		var local = s.MaxRetries is null && s.ForceNode is null && !s.Allow503 && !s.RequestDisablesPing && !s.RequestDisablesSniff
			? null
			: new RequestConfiguration
			{
				MaxRetries = s.MaxRetries,
				ForceNode = s.ForceNode is { } f ? uris[f] : null,
				AllowedStatusCodes = s.Allow503 ? [503] : null,
				DisablePings = s.RequestDisablesPing ? true : null,
				DisableSniff = s.RequestDisablesSniff ? true : null
			};

		bool success = false;
		string? thrown = null;
		string? debug = null;
		string? failure = null;
		IReadOnlyList<(int, Elastic.Transport.Diagnostics.Auditing.AuditEvent)>? audited = null;
		try
		{
			var path = new EndpointPath(HttpMethod.GET, "/");
			var response = isAsync
				? transport.RequestAsync<VoidResponse>(path, null, null, local, cancel.Token).GetAwaiter().GetResult()
				: transport.Request<VoidResponse>(path, null, null, local);
			success = response.ApiCallDetails.HasSuccessfulStatusCode && response.ApiCallDetails.HasExpectedContentType;
			debug = response.ApiCallDetails.DebugInformation;
			audited = CallsOf(response.ApiCallDetails.AuditTrail);
		}
		catch (Exception e)
		{
			thrown = e.GetType().Name;
			debug = e.ToString();
			audited = e is TransportException { AuditTrail: { } trail } ? CallsOf(trail) : null;
			failure = e switch
			{
				TransportException { FailureReason: { } reason } => reason.ToString(),
				PipelineException pe => pe.FailureReason.ToString(),
				_ => e.GetType().Name
			};
		}

		var nodes = pool.Nodes;
		return new Outcome(
			invoker.Calls,
			success,
			thrown,
			nodes.Where(n => !n.IsAlive).Select(n => n.Uri.Port).OrderBy(p => p).ToList(),
			nodes.Select(n => n.Uri.Port).ToList(),
			debug,
			failure,
			audited,
			invoker.Expected.ToList()
		);
	}

	/// <summary>
	/// Several requests, one after another, on one transport: what a pool remembers between them (which nodes are out of rotation until
	/// when, the cursor) is what is being tested. Each step has its own answers, and starts <see cref="Step.AdvanceSeconds"/> after the last.
	/// </summary>
	public static IReadOnlyList<Outcome> RunSequence(
		PoolKind pool,
		bool pingEnabled,
		bool sniffOnStartup,
		bool sniffOnFault,
		IReadOnlyList<RequestScenario> steps,
		IReadOnlyList<int> advance,
		bool isAsync
	)
	{
		var first = steps[0];
		var clock = new TestableDateTimeProvider();
		using var cancel = new CancellationTokenSource();
		var invoker = new ScriptedInvoker(first, clock, cancel);
		var uris = Enumerable.Range(0, first.Nodes).Select(i => new Uri($"http://127.0.0.1:{RequestScenario.BasePort + i}")).ToArray();
		NodePool nodePool = pool switch
		{
			PoolKind.Single => new SingleNodePool(uris[0]),
			PoolKind.Static => new StaticNodePool(uris, randomize: false),
			PoolKind.Sticky => new StickyNodePool(uris),
			PoolKind.Sniffing => new SniffingNodePool(uris, randomize: false),
			_ => new StickySniffingNodePool(uris)
		};
		nodePool.DateTimeProvider = clock;

		using var config = new TransportConfiguration(
			nodePool,
			invoker,
			productRegistration: new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		)
		{
			DisablePings = !pingEnabled,
			SniffsOnStartup = sniffOnStartup,
			SniffsOnConnectionFault = sniffOnFault,
			SniffInformationLifeSpan = TimeSpan.FromHours(1),
			ThrowExceptions = false,
			MaxRetryTimeout = TimeSpan.FromSeconds(60),
			RequestTimeout = TimeSpan.FromSeconds(60),
		};
		var transport = new DistributedTransport(config);
		var outcomes = new List<Outcome>();

		for (var i = 0; i < steps.Count; i++)
		{
			var s = steps[i];
			invoker.Current = s;
			invoker.Begin();
			clock.ChangeTime(t => t.AddSeconds(advance[i]));
			var local = s.MaxRetries is null ? null : new RequestConfiguration { MaxRetries = s.MaxRetries };

			var success = false;
			string? thrown = null;
			try
			{
				var path = new EndpointPath(HttpMethod.GET, "/");
				var response = isAsync
					? transport.RequestAsync<VoidResponse>(path, null, null, local, CancellationToken.None).GetAwaiter().GetResult()
					: transport.Request<VoidResponse>(path, null, null, local);
				success = response.ApiCallDetails.HasSuccessfulStatusCode && response.ApiCallDetails.HasExpectedContentType;
			}
			catch (Exception e)
			{
				thrown = e.GetType().Name;
			}

			var nodes = nodePool.Nodes;
			outcomes.Add(
				new Outcome(
					invoker.Calls.ToList(),
					success,
					thrown,
					nodes.Where(n => !n.IsAlive).Select(n => n.Uri.Port).OrderBy(p => p).ToList(),
					nodes.Select(n => n.Uri.Port).ToList()
				)
			);
		}

		return outcomes;
	}
}

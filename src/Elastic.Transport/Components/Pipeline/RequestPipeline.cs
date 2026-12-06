// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Elastic.Transport.Diagnostics;
using Elastic.Transport.Diagnostics.Auditing;
using Elastic.Transport.Extensions;
using Elastic.Transport.Products;
using static Elastic.Transport.Diagnostics.Auditing.AuditEvent;

namespace Elastic.Transport;

/// Models the workflow of a request to multiple nodes
internal sealed class RequestPipeline
{
	private readonly IRequestInvoker _requestInvoker;
	private readonly NodePool _nodePool;
	private readonly BoundConfiguration _boundConfiguration;
	private readonly DateTimeProvider _dateTimeProvider;
	private readonly MemoryStreamFactory _memoryStreamFactory;
	private readonly Func<Node, bool> _nodePredicate;
	private readonly ProductRegistration _productRegistration;
	private readonly ITransportConfiguration _settings;

	/// <inheritdoc cref="RequestPipeline" />
	internal RequestPipeline(BoundConfiguration boundConfiguration)
	{
		_boundConfiguration = boundConfiguration;
		_settings = boundConfiguration.ConnectionSettings;
		_nodePool = boundConfiguration.ConnectionSettings.NodePool;
		_requestInvoker = boundConfiguration.ConnectionSettings.RequestInvoker;
		_dateTimeProvider = boundConfiguration.ConnectionSettings.DateTimeProvider ?? DefaultDateTimeProvider.Default;
		_memoryStreamFactory = boundConfiguration.MemoryStreamFactory;
		_productRegistration = boundConfiguration.ConnectionSettings.ProductRegistration;
		_nodePredicate = boundConfiguration.ConnectionSettings.NodePredicate ?? _productRegistration.NodePredicate;
	}

	private RequestConfiguration PingAndSniffRequestConfiguration
	{
		// Lazily loaded when first required, since not all node pools and configurations support pinging and sniffing.
		// This avoids allocating 192B per request for those which do not need to ping or sniff.
		get
		{
			if (field is not null)
				return field;

			field = new RequestConfiguration
			{
				PingTimeout = PingTimeout,
				RequestTimeout = PingTimeout,
				Authentication = _boundConfiguration.AuthenticationHeader,
				HttpPipeliningEnabled = _boundConfiguration.HttpPipeliningEnabled,
				ForceNode = _boundConfiguration.ForceNode
			};

			return field;
		}
		set;
	}

	private bool DepletedRetries(DateTimeOffset startedOn, int attemptedNodes) => attemptedNodes >= MaxRetries + 1 || IsTakingTooLong(startedOn);

	private bool FirstPoolUsageNeedsSniffing =>
		!RequestDisabledSniff && _nodePool.SupportsReseeding && _settings.SniffsOnStartup && !_nodePool.SniffedOnStartup;

	private bool IsTakingTooLong(DateTimeOffset startedOn)
	{
		// The whole request, retries included, gets MaxRetryTimeout (which defaults to RequestTimeout).
		var timeout = _boundConfiguration.MaxRetryTimeout;

		// Infinite is -1 ms: without this it would be taken for a limit that has already passed, and no node would ever be attempted.
		if (timeout == Timeout.InfiniteTimeSpan)
			return false;

		var now = _dateTimeProvider.Now();

		//we apply a soft margin so that if a request times out at 59 seconds when the maximum is 60 we also abort.
		var margin = timeout.TotalMilliseconds / 100.0 * 98;
		var marginTimeSpan = TimeSpan.FromMilliseconds(margin);
		var timespanCall = now - startedOn;
		var tookToLong = timespanCall >= marginTimeSpan;
		return tookToLong;
	}

	// A request may try every node of the pool and no more. A sniff can change the pool during the request, or since the configuration was
	// bound: the limit never falls below what the pool allowed then (a request that failed on a node the sniff dropped may still try the
	// ones that are left), and rises when the pool has grown (a seed node that sniffed the cluster must retry across it).
	private int MaxRetries => Math.Min(_boundConfiguration.ConfiguredMaxRetries, Math.Max(_boundConfiguration.PoolMaxRetriesWhenBound, _nodePool.MaxRetries));


	private IEnumerable<Node> SniffNodes(Auditor? auditor) => _nodePool.CreateView(auditor).ToList().OrderBy(n => _productRegistration.SniffOrder(n));

	private bool SniffsOnConnectionFailure => !RequestDisabledSniff && _nodePool.SupportsReseeding && _settings.SniffsOnConnectionFault;

	private bool SniffsOnStaleCluster => !RequestDisabledSniff && _nodePool.SupportsReseeding && _settings.SniffInformationLifeSpan.HasValue;

	private bool StaleClusterState
	{
		get
		{
			if (!SniffsOnStaleCluster)
				return false;

			// ReSharper disable once PossibleInvalidOperationException
			// already checked by SniffsOnStaleCluster
			var sniffLifeSpan = _settings.SniffInformationLifeSpan!.Value;

			var now = _dateTimeProvider.Now();
			var lastSniff = _nodePool.LastUpdate;

			return sniffLifeSpan < now - lastSniff && !_nodePool.StaleSniffBackedOff(now);
		}
	}

	private TimeSpan PingTimeout => _boundConfiguration.PingTimeout;

	private bool RequestDisabledSniff => _boundConfiguration.DisableSniff;

	private TimeSpan RequestTimeout => _boundConfiguration.RequestTimeout;

	/// Emit <see cref="AuditEvent.CancellationRequested"/> event
	public void AuditCancellationRequested(Auditor? auditor) => auditor?.Emit(CancellationRequested);

	/// Ensures a response is returned with <see cref="ApiCallDetails"/>
	public void BadResponse<TResponse>(
		ref TResponse? response,
		ApiCallDetails? callDetails,
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		TransportException exception,
		IReadOnlyCollection<Audit>? auditTrail
	) where TResponse : TransportResponse, new()
	{
		if (response == null)
		{
			//make sure we copy over the error body in case we disabled direct streaming.
			var s = callDetails?.ResponseBodyInBytes == null ? Stream.Null : ReadOnlyStreams.Over(_memoryStreamFactory, callDetails.ResponseBodyInBytes);
			var m = callDetails?.ResponseContentType ?? BoundConfiguration.DefaultContentType;
			response = _requestInvoker.ResponseFactory.Create<TResponse>(
				endpoint,
				boundConfiguration,
				postData,
				exception,
				callDetails?.HttpStatusCode,
				null,
				s,
				m,
				callDetails?.ResponseBodyInBytes?.Length ?? -1,
				null,
				null
			);
		}

		response.ApiCallDetails.AuditTrail = auditTrail;
	}

	/// <summary>
	/// Calls the product's API endpoint, ensuring rich enough exceptions are thrown. The call is in three parts, so that a caller
	/// that awaits it (<see cref="DistributedTransport"/>) does so in its own state machine: a method of its own to wrap the audit
	/// around the await would be one more state machine, allocated on the heap for every request that really does I/O.
	/// <code>
	/// var audit = pipeline.BeginCall(endpoint, auditor);
	/// try { var response = await pipeline.Invoker.RequestAsync(...); pipeline.EndCall(audit, response, auditor); }
	/// catch (Exception e) when (audit is not null) { pipeline.FailCall(audit, e); throw; }
	/// finally { audit?.Dispose(); }
	/// </code>
	/// </summary>
	internal Auditable? BeginCall(Endpoint endpoint, Auditor? auditor) => auditor?.Add(HealthyResponse, _dateTimeProvider, endpoint.Node);

	/// <summary>The response has arrived: attach the audit trail, throw for bad credentials, and mark the audit when the answer is bad.</summary>
	internal void EndCall(Auditable? audit, TransportResponse response, Auditor? auditor)
	{
		response.ApiCallDetails.AuditTrail = auditor;

		ThrowBadAuthPipelineExceptionWhenNeeded(response.ApiCallDetails, response);

		if (!response.ApiCallDetails.HasSuccessfulStatusCodeAndExpectedContentType && audit is not null)
		{
			var @event = response.ApiCallDetails.HttpStatusCode != null ? AuditEvent.BadResponse : BadRequest;
			audit.Event = @event;
		}
	}

	/// <summary>The call threw: mark the audit with what happened.</summary>
	internal static void FailCall(Auditable audit, Exception e)
	{
		// an answer that was refused (bad credentials come as a pipeline exception that carries the response) is a bad response, not a bad request
		var answered = e switch
		{
			TransportException t => t.ApiCallDetails?.HttpStatusCode != null,
			PipelineException p => p.Response?.ApiCallDetails?.HttpStatusCode != null,
			_ => false
		};
		audit.Event = answered ? AuditEvent.BadResponse : BadRequest;
		audit.Exception = e;
	}

	/// Call the product's API endpoint ensuring rich enough exceptions are thrown
	public TResponse CallProductEndpoint<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		Auditor? auditor
	) where TResponse : TransportResponse, new()
	{
		using var audit = BeginCall(endpoint, auditor);
		try
		{
			var response = _requestInvoker.Request<TResponse>(endpoint, boundConfiguration, postData);
			EndCall(audit, response, auditor);
			return response;
		}
		catch (Exception e) when (audit is not null)
		{
			FailCall(audit, e);
			throw;
		}
	}

	/// The request invoker's answer, with nothing around it: <see cref="BeginCall"/>, <see cref="EndCall"/> and <see cref="FailCall"/> do the rest.
	internal Task<TResponse> InvokeAsync<TResponse>(
		Endpoint endpoint,
		BoundConfiguration boundConfiguration,
		PostData? postData,
		CancellationToken cancellationToken
	) where TResponse : TransportResponse, new() => _requestInvoker.RequestAsync<TResponse>(endpoint, boundConfiguration, postData, cancellationToken);

	/// Create a rich enough <see cref="TransportException"/>
	public TransportException? CreateClientException<TResponse>(
		TResponse? response,
		ApiCallDetails? callDetails,
		Endpoint endpoint,
		Auditor? auditor,
		DateTimeOffset startedOn,
		int attemptedNodes,
		List<PipelineException>? seenExceptions,
		CancellationToken cancellationToken = default
	) where TResponse : TransportResponse, new()
	{
		if (_productRegistration.IsValidResponse(callDetails))
			return null;

		var pipelineFailure = callDetails?.HttpStatusCode != null ? PipelineFailure.BadResponse : PipelineFailure.BadRequest;
		var innerException = callDetails?.OriginalException;
		if (seenExceptions is not null && seenExceptions.HasAny(out var exs))
		{
			pipelineFailure = exs!.Last().FailureReason;
			innerException = exs.AsAggregateOrFirst();
		}

		var statusCode = callDetails?.HttpStatusCode != null ? callDetails.HttpStatusCode.Value.ToString(CultureInfo.InvariantCulture) : "unknown";
		var resource = callDetails == null ? "unknown resource" : $"Status code {statusCode} from: {callDetails.HttpMethod} {callDetails.Uri?.PathAndQuery}";

		var exceptionMessage = innerException?.Message ?? "Request failed to execute";

		// A known error (a 400, a 500) or bad credentials end the request on the node that gave them: no other node is asked, so it was not the
		// time, nor the retries, that ran out, however long that one call took or however many nodes were tried before it.
		var lastSeen = seenExceptions is { Count: > 0 } ? seenExceptions[seenExceptions.Count - 1] : null;
		var endedOnTheNode = lastSeen is { Recoverable: false } ||
			callDetails is { HasSuccessfulStatusCodeAndExpectedContentType: false, SuccessOrKnownError: true };

		if (endedOnTheNode)
		{
			// the reason is the answer itself: bad credentials say so, and an error response is a bad response
			if (lastSeen is not { Recoverable: false })
				pipelineFailure = callDetails?.HttpStatusCode != null ? PipelineFailure.BadResponse : PipelineFailure.BadRequest;
		}
		else if (cancellationToken.IsCancellationRequested)
		{
			// the caller ended it: not the nodes' failure, and not the time or the retries running out
			pipelineFailure = PipelineFailure.Cancelled;
			exceptionMessage = "The request was cancelled by the caller";
		}
		else if (IsTakingTooLong(startedOn))
		{
			pipelineFailure = PipelineFailure.MaxTimeoutReached;
			auditor?.Emit(MaxTimeoutReached);
			exceptionMessage = "Maximum timeout reached while retrying request";
		}
		else if (attemptedNodes >= MaxRetries && MaxRetries > 0)
		{
			pipelineFailure = PipelineFailure.MaxRetriesReached;
			auditor?.Emit(MaxRetriesReached);
			exceptionMessage = "Maximum number of retries reached";

			var now = _dateTimeProvider.Now();
			var activeNodes = _nodePool.Nodes.Count(n => n.IsAlive || n.DeadUntil <= now);
			if (attemptedNodes >= activeNodes)
			{
				auditor?.Emit(FailedOverAllNodes);
				exceptionMessage += ", failed over to all the known alive nodes before failing";
			}
		}

#if NET
		exceptionMessage += !exceptionMessage.EndsWith('.') ? $". Call: {resource}" : $" Call: {resource}";
#else
		exceptionMessage += !exceptionMessage.EndsWith(".", StringComparison.Ordinal) ? $". Call: {resource}" : $" Call: {resource}";
#endif
		if (response != null && _productRegistration.TryGetServerErrorReason(response, out var reason))
			exceptionMessage += $". ServerError: {reason}";

		var clientException = new TransportException(pipelineFailure, exceptionMessage, innerException)
		{
			Endpoint = endpoint,
			ApiCallDetails = callDetails,
			AuditTrail = auditor
		};

		return clientException;
	}

	/// Routine for the first call into the product, potentially sniffing to discover the network topology
	public void FirstPoolUsage(SemaphoreSlim semaphore, Auditor? auditor)
	{
		if (!FirstPoolUsageNeedsSniffing)
			return;

		if (!semaphore.Wait(RequestTimeout))
		{
			if (FirstPoolUsageNeedsSniffing)
				throw new PipelineException(PipelineFailure.CouldNotStartSniffOnStartup, null);

			return;
		}

		if (!FirstPoolUsageNeedsSniffing)
		{
			_ = semaphore.Release();
			return;
		}

		try
		{
			using (auditor?.Add(SniffOnStartup, _dateTimeProvider))
			{
				Sniff(auditor);
				_nodePool.MarkAsSniffed();
			}
		}
		finally
		{
			_ = semaphore.Release();
		}
	}

	/// <inheritdoc cref="FirstPoolUsage"/>
	public async Task FirstPoolUsageAsync(SemaphoreSlim semaphore, Auditor? auditor, CancellationToken cancellationToken)
	{
		if (!FirstPoolUsageNeedsSniffing)
			return;

		// TODO cancellationToken could throw here and will bubble out as OperationCancelledException
		// everywhere else it would bubble out wrapped in a `UnexpectedTransportException`
		var success = await semaphore.WaitAsync(RequestTimeout, cancellationToken).ConfigureAwait(false);
		if (!success)
		{
			if (FirstPoolUsageNeedsSniffing)
				throw new PipelineException(PipelineFailure.CouldNotStartSniffOnStartup, null);

			return;
		}

		if (!FirstPoolUsageNeedsSniffing)
		{
			_ = semaphore.Release();
			return;
		}
		try
		{
			using (auditor?.Add(SniffOnStartup, _dateTimeProvider))
			{
				await SniffAsync(auditor, null, cancellationToken).ConfigureAwait(false);
				_nodePool.MarkAsSniffed();
			}
		}
		finally
		{
			_ = semaphore.Release();
		}
	}

	/// Mark <paramref name="node"/> as alive putting it back in rotation.
	public void MarkAlive(Node node)
	{
		var previous = node.MarkAliveReturningPrevious();
		// a node that was never out of rotation answering is not news
		if (previous.Value is not (NodeDead or NodeResurrected))
			return;

		TransportMetrics.RecordNodeRecovered(node);
		if (_settings.OnNodeStateChanged is { } callback)
			NotifyNodeStateChanged(callback, new NodeStateChange(node, NodeStateChangeKind.Recovered, null, previous.FailedAttempts));
	}

	/// Mark <paramref name="node"/> as dead, taking it out of rotation.
	public void MarkDead(Node node)
	{
		var deadUntil = _dateTimeProvider.DeadTime(node.FailedAttempts, _settings.DeadTimeout, _settings.MaxDeadTimeout);
		if (!node.MarkDeadUnlessDead(deadUntil))
			return;

		TransportMetrics.RecordNodeDead(node);
		if (_settings.OnNodeStateChanged is { } callback)
			NotifyNodeStateChanged(callback, new NodeStateChange(node, NodeStateChangeKind.MarkedDead, deadUntil, node.FailedAttempts));
	}

	// Runs in the middle of failing over, on the thread of the request: what the callback throws must not turn a retry into a failure.
	private static void NotifyNodeStateChanged(Action<NodeStateChange> callback, NodeStateChange change)
	{
		try
		{
			callback(change);
		}
		catch
		{
			// a callback that throws is a callback that is broken, and has no one to tell: the request goes on
		}
	}

	/// Fast path for <see cref="MoveNext"/> if only a single node could ever be yielded this save an IEnumerator allocation
	public bool TryGetSingleNode(out Node? node)
	{
		// A request that forces a node is walked by MoveNext, which offers that node and no other.
		// The questions that cost nothing come first: reading Nodes on a pool that reseeds clones every node.
		if (
			_boundConfiguration.ForceNode == null && !_nodePool.SupportsPinging && !_nodePool.SupportsReseeding && _nodePool.Nodes.Count <=
				1 && _nodePool.MaxRetries <= _nodePool.Nodes.Count
		)
		{
			node = _nodePool.Nodes.FirstOrDefault();

			if (node is not null && _nodePredicate(node))
				return true;
		}

		node = null;
		return false;
	}

	/// <summary>
	/// Offers the next node to try, in <see cref="RequestAttempt.Current"/>, or returns false when the request is out of
	/// nodes, retries or time. The walk's state is the request's own (<paramref name="attempt"/>), never the pipeline's.
	/// </summary>
	public bool MoveNext(RequestAttempt attempt, DateTimeOffset startedOn, Auditor? auditor)
	{
		if (_boundConfiguration.ForceNode != null)
		{
			if (attempt.ForcedNodeOffered)
				return false;

			attempt.ForcedNodeOffered = true;
			attempt.Current = new Node(_boundConfiguration.ForceNode);
			return true;
		}

		while (true)
		{
			if (attempt.View is null)
			{
				// A reseed (after a sniff) makes the walk start again from a fresh view. We allow only 100 of these per
				// call, and they are still bound to the overall max retry count and timeout.
				if (attempt.Views >= 100 || DepletedRetries(startedOn, attempt.AttemptedNodes))
					return false;

				attempt.Views++;
				attempt.View = _nodePool.CreateView(auditor).GetEnumerator();
			}
			else if (attempt.RefreshRequested)
			{
				// A sniff during the last node's turn reseeded the pool.
				attempt.RefreshRequested = false;
				attempt.EndView();
				continue;
			}

			// The budget is read from the request's own state at every step.
			if (!attempt.View.MoveNext() || DepletedRetries(startedOn, attempt.AttemptedNodes))
			{
				// Unless a refresh was requested we do not walk more than a single view.
				attempt.EndView();
				return false;
			}

			var node = attempt.View.Current;
			if (!_nodePredicate(node))
				continue;

			attempt.Current = node;
			return true;
		}
	}

	/// ping <paramref name="node"/> as a fast path ensuring its alive
	public void Ping(Node node, Auditor? auditor) => PingCoreAsync(false, node, auditor).EnsureCompleted();

	/// ping <paramref name="node"/> as a fast path ensuring its alive
	public Task PingAsync(Node node, Auditor? auditor, CancellationToken cancellationToken = default) =>
		PingCoreAsync(true, node, auditor, cancellationToken).AsTask();

	private async ValueTask PingCoreAsync(bool isAsync, Node node, Auditor? auditor, CancellationToken cancellationToken = default)
	{
		if (!_productRegistration.SupportsPing)
			return;
		if (PingDisabled(node))
			return;

		var pingEndpoint = _productRegistration.CreatePingEndpoint(node, PingAndSniffRequestConfiguration);

		using var audit = auditor?.Add(PingSuccess, _dateTimeProvider, node);

		TransportResponse? response;

		try
		{
			response = isAsync
				? await _productRegistration.PingAsync(_requestInvoker, pingEndpoint, _boundConfiguration, cancellationToken).ConfigureAwait(false)
				: _productRegistration.Ping(_requestInvoker, pingEndpoint, _boundConfiguration);

			ThrowBadAuthPipelineExceptionWhenNeeded(response.ApiCallDetails);

			//ping should not silently accept bad but valid http responses
			if (!response.ApiCallDetails.HasSuccessfulStatusCodeAndExpectedContentType)
			{
				var pipelineFailure = response.ApiCallDetails.HttpStatusCode != null ? PipelineFailure.BadResponse : PipelineFailure.BadRequest;
				throw new PipelineException(pipelineFailure, response.ApiCallDetails.OriginalException) { Response = response };
			}

			TransportMetrics.RecordClusterOperation("ping", TransportMetrics.Success);
		}
		// A caller who cancels wants the request to stop, not a node that failed its ping: the cancellation goes out as it is, as it does
		// from the call itself.
		catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
		{
			var pipelineException = e as PipelineException;
			response = pipelineException?.Response;
			TransportMetrics.RecordClusterOperation(
				"ping",
				pipelineException is { FailureReason: PipelineFailure.BadAuthentication }
					? nameof(PipelineFailure.BadAuthentication)
					: nameof(PipelineFailure.PingFailure)
			);
			if (audit is not null)
			{
				audit.Event = PingFailure;
				audit.Exception = e;
			}
			// Bad credentials will not be better on the next node: let it through as it is (it is not recoverable), as
			// PipelineFailure.BadAuthentication promises, instead of wrapping it as a ping failure that moves on to the next node.
			if (pipelineException is { FailureReason: PipelineFailure.BadAuthentication })
				throw;

			throw new PipelineException(PipelineFailure.PingFailure, e) { Response = response };
		}
	}

	/// Discover the products network topology to yield all available nodes
	public void Sniff(Auditor? auditor, RequestAttempt? attempt = null) => SniffCoreAsync(false, auditor, attempt).EnsureCompleted();

	/// Discover the products network topology to yield all available nodes
	public Task SniffAsync(Auditor? auditor, RequestAttempt? attempt = null, CancellationToken cancellationToken = default) =>
		SniffCoreAsync(true, auditor, attempt, cancellationToken).AsTask();

	private async ValueTask SniffCoreAsync(bool isAsync, Auditor? auditor, RequestAttempt? attempt, CancellationToken cancellationToken = default)
	{
		if (!_productRegistration.SupportsSniff)
			return;

		var exceptions = new List<Exception>();

		foreach (var node in SniffNodes(auditor))
		{
			var sniffEndpoint = _productRegistration.CreateSniffEndpoint(node, PingAndSniffRequestConfiguration, _settings);
			using var audit = auditor?.Add(SniffSuccess, _dateTimeProvider, node);

			Tuple<TransportResponse, IReadOnlyCollection<Node>> result;

			try
			{
				result = isAsync
					? await _productRegistration.SniffAsync(
						_requestInvoker,
						_nodePool.UsingSsl,
						sniffEndpoint,
						_boundConfiguration,
						cancellationToken
					).ConfigureAwait(false)
					: _productRegistration.Sniff(_requestInvoker, _nodePool.UsingSsl, sniffEndpoint, _boundConfiguration);

				ThrowBadAuthPipelineExceptionWhenNeeded(result.Item1.ApiCallDetails);

				//sniff should not silently accept bad but valid http responses
				if (!result.Item1.ApiCallDetails.HasSuccessfulStatusCodeAndExpectedContentType)
				{
					var pipelineFailure = result.Item1.ApiCallDetails.HttpStatusCode != null ? PipelineFailure.BadResponse : PipelineFailure.BadRequest;
					throw new PipelineException(pipelineFailure, result.Item1.ApiCallDetails.OriginalException) { Response = result.Item1 };
				}

				_nodePool.Reseed(result.Item2);
				if (attempt is not null)
					attempt.RefreshRequested = true;

				TransportMetrics.RecordClusterOperation("sniff", TransportMetrics.Success);
				return;
			}
			// as for a ping: cancelling the request is not a node that failed its sniff
			catch (Exception e) when (!(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
			{
				if (audit is not null)
				{
					audit.Event = SniffFailure;
					audit.Exception = e;
				}
				exceptions.Add(e);

				// Bad credentials will not get better on the next node.
				if (e is PipelineException { FailureReason: PipelineFailure.BadAuthentication })
					break;
			}
		}

		// Only give up once every node has had its chance.
		if (exceptions.Count > 0)
		{
			TransportMetrics.RecordClusterOperation("sniff", nameof(PipelineFailure.SniffFailure));
			throw new PipelineException(PipelineFailure.SniffFailure, exceptions.AsAggregateOrFirst());
		}
	}

	/// sniff the topology when a connection failure happens
	public void SniffOnConnectionFailure(Auditor? auditor, RequestAttempt? attempt = null)
	{
		if (!SniffsOnConnectionFailure)
			return;

		if (!_nodePool.TryBeginSniff())
			return;

		try
		{
			using (auditor?.Add(SniffOnFail, _dateTimeProvider))
				Sniff(auditor, attempt);
		}
		finally
		{
			_nodePool.EndSniff();
		}
	}

	/// sniff the topology when a connection failure happens
	public async Task SniffOnConnectionFailureAsync(Auditor? auditor, RequestAttempt? attempt, CancellationToken cancellationToken)
	{
		if (!SniffsOnConnectionFailure)
			return;

		if (!_nodePool.TryBeginSniff())
			return;

		try
		{
			using (auditor?.Add(SniffOnFail, _dateTimeProvider))
				await SniffAsync(auditor, attempt, cancellationToken).ConfigureAwait(false);
		}
		finally
		{
			_nodePool.EndSniff();
		}
	}

	/// sniff the topology after a set period to ensure it's up to date
	public void SniffOnStaleCluster(Auditor? auditor, RequestAttempt? attempt = null)
	{
		if (!StaleClusterState || !_nodePool.TryBeginSniff())
			return;

		try
		{
			using (auditor?.Add(AuditEvent.SniffOnStaleCluster, _dateTimeProvider))
			{
				Sniff(auditor, attempt);
				_nodePool.MarkAsSniffed();
			}
		}
		catch (PipelineException)
		{
			_nodePool.BackOffStaleSniff(_dateTimeProvider.Now() + (_settings.DeadTimeout ?? TimeSpan.FromMinutes(1)));
			throw;
		}
		finally
		{
			_nodePool.EndSniff();
		}
	}

	/// sniff the topology after a set period to ensure its up to date
	public async Task SniffOnStaleClusterAsync(Auditor? auditor, RequestAttempt? attempt, CancellationToken cancellationToken)
	{
		if (!StaleClusterState || !_nodePool.TryBeginSniff())
			return;

		try
		{
			using (auditor?.Add(AuditEvent.SniffOnStaleCluster, _dateTimeProvider))
			{
				await SniffAsync(auditor, attempt, cancellationToken).ConfigureAwait(false);
				_nodePool.MarkAsSniffed();
			}
		}
		catch (PipelineException)
		{
			_nodePool.BackOffStaleSniff(_dateTimeProvider.Now() + (_settings.DeadTimeout ?? TimeSpan.FromMinutes(1)));
			throw;
		}
		finally
		{
			_nodePool.EndSniff();
		}
	}

	/// emit <see cref="AuditEvent.NoNodesAttempted"/> event in case no nodes were available
	public void ThrowNoNodesAttempted(Endpoint endpoint, Auditor? auditor, List<PipelineException>? seenExceptions)
	{
		var clientException = new TransportException(PipelineFailure.NoNodesAttempted, RequestPipelineStatics.NoNodesAttemptedMessage);
		using (auditor?.Add(NoNodesAttempted, _dateTimeProvider))
			throw new UnexpectedTransportException(clientException, seenExceptions) { Endpoint = endpoint, AuditTrail = auditor };
	}

	private bool PingDisabled(Node node) => _boundConfiguration.DisablePings || !node.IsResurrected;

	private static void ThrowBadAuthPipelineExceptionWhenNeeded(ApiCallDetails details, TransportResponse? response = null)
	{
		if (details.HttpStatusCode == 401)
			throw new PipelineException(PipelineFailure.BadAuthentication, details.OriginalException) { Response = response };
	}
}

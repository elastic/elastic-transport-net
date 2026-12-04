// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;

namespace Elastic.Transport.Properties.Tests;

/// <summary>How a request ends, in the words of the old request pipeline diagram (<c>pipeline.png</c>): its red parallelograms.</summary>
public enum Exit
{
	Success,
	BadAuth,
	BadResponse,
	MaxRetry,
	RetryTimeout,
	BadSniff
}

/// <summary>
/// Where the shipped transport and the old diagram differ, one switch each. <see cref="Diagram"/> is the picture to the letter;
/// <see cref="Shipped"/> is the picture with the differences that were decided on. A switch that does nothing is a difference nobody
/// can see, so each one has a property that shows the two readings disagree.
/// </summary>
public sealed record Dialect(
	/// <summary>The diagram: <c>MaxRetries = max(0, min(3, seeds - 1))</c> when none is given. Shipped: a request may try every node.</summary>
	bool CapsDefaultRetriesAtThree,
	/// <summary>The diagram only looks at stale cluster information when the pool was used before. Shipped: before every node, the first too.</summary>
	bool StaleCheckSkipsFirstUse,
	/// <summary>The diagram ends the request with Bad Sniff when the sniff after a failure (or of a stale cluster) fails. Shipped: it is housekeeping, and the request goes on.</summary>
	bool HousekeepingSniffFailureEndsRequest,
	/// <summary>The diagram asks the next node when a sniff lists no nodes. Shipped: an empty answer still says how the cluster is, and the pool keeps what it has.</summary>
	bool EmptySniffTriesNextNode,
	/// <summary>The diagram asks every known node to sniff. Shipped: the nodes in rotation (a dead one is not asked, unless all are dead).</summary>
	bool SniffAsksDeadNodes,
	/// <summary>The diagram ends a request with Bad Auth when a sniff meets bad credentials. Shipped: Bad Sniff, with the bad credentials as its cause.</summary>
	bool SniffBadAuthEndsWithBadAuth
)
{
	public static readonly Dialect Diagram = new(true, true, true, true, true, true);
	public static readonly Dialect Shipped = new(false, false, false, false, false, false);
}

/// <summary>
/// The request pipeline diagram, to the letter, as a small program: a request on a pool nobody has used, ending in one of the diagram's exits.
/// It knows nothing of the transport's code. What it says about a single request is compared with what the transport does: where they differ,
/// the diagram is old, or the transport has a fault, and <see cref="Dialect"/> lists the differences that are decisions.
/// </summary>
public static class DiagramSpec
{
	private enum Reply
	{
		Success,
		/// <summary>An answer that is an error no other node would answer differently (400, 500): "retriable?" says no.</summary>
		NotRetriable,
		/// <summary>An answer that is an error another node may not give (502, 503, 504, a refused connection, the wrong content type).</summary>
		Retriable,
		/// <summary>401.</summary>
		AuthException
	}

	private static Reply Classify(RequestScenario s, int node) => s.Answers[node] switch
	{
		Answer.Ok => Reply.Success,
		Answer.ServerError when s.Allow503 => Reply.Success,
		Answer.Unauthorized => Reply.AuthException,
		Answer.InternalError or Answer.BadRequest => Reply.NotRetriable,
		_ => Reply.Retriable
	};

	public static (IReadOnlyList<Call> Calls, Exit Exit) Run(RequestScenario s, Dialect d)
	{
		var walk = new Walker(s, d);
		var exit = walk.Go();
		return (walk.Calls, exit);
	}

	private sealed class Walker(RequestScenario s, Dialect d)
	{
		public readonly List<Call> Calls = [];

		// the pool: the nodes in the order it hands them out, which of them are out of rotation, and where its cursor is
		private List<int> _pool = Enumerable.Range(0, s.Nodes).ToList();
		private readonly HashSet<int> _outOfRotation = [];
		private int _cursor = -1;

		// seconds since the pool was made; the request's own time is what has passed since it started
		private readonly double _started = s.StaleBefore ? 2 * 3600 : 0;
		private double _clock = s.StaleBefore ? 2 * 3600 : 0;
		private double _lastUpdate;
		private double _sniffBackedOffUntil = double.NegativeInfinity;
		private bool _refresh;

		// bumped when a sniff replaces the pool: what happens to a node of the old pool no longer touches the new one
		private int _generation;

		// "MaxRetries = maxretries? || max(0, min(3, number of seeds - 1))": the seeds are the nodes the pool had when the request started
		private readonly int _seeds = s.Nodes;

		private double Elapsed => _clock - _started;

		private int PoolMaxRetries => s.Pool == PoolKind.Single ? 0 : _pool.Count - 1;

		// the budget never falls below what the pool allowed at the start, and rises when a sniff made the pool bigger
		private int MaxRetries
		{
			get
			{
				if (s.ForceNode is not null)
					return 0;
				var atStart = s.Pool == PoolKind.Single ? 0 : _seeds - 1;
				var configured = s.MaxRetries ?? (d.CapsDefaultRetriesAtThree ? Math.Max(0, Math.Min(3, atStart)) : int.MaxValue);
				return Math.Min(configured, Math.Max(atStart, PoolMaxRetries));
			}
		}

		public Exit Go()
		{
			// "first usage of pool" -> "sniff on startup" -> "Sniff Cluster"
			if (s.SniffsAllowed && s.SniffOnStartup && SniffCluster() is { } failed)
				return failed;

			return s.Pool == PoolKind.Single && s.ForceNode is null ? SingleNode() : Walk();
		}

		private bool IsStale() => _clock - _lastUpdate > 3600 && _clock >= _sniffBackedOffUntil;

		private void Call(int node, CallKind kind)
		{
			Calls.Add(new Call(RequestScenario.BasePort + node, kind));
			if (kind == CallKind.Call)
				_clock += s.LatencySeconds[node];
		}

		// ---- "Sniff Cluster" (the second diagram on the right): null when it got the topology, the exit when it did not ----
		private Exit? SniffCluster()
		{
			var nodes = d.SniffAsksDeadNodes ? _pool.OrderBy(i => i).ToList() : View().OrderBy(i => i).ToList();
			foreach (var node in nodes)
			{
				Call(node, CallKind.Sniff);
				switch (s.Sniffs[node])
				{
					case Probe.Ok:
						if (s.SniffResult.Length == 0 && d.EmptySniffTriesNextNode)
							continue; // "sniff returns nodes?" no: "nodes left?"
						Reseed();
						return null;
					case Probe.Unauthorized:
						// "valid response code" no -> "bad auth" yes
						return d.SniffBadAuthEndsWithBadAuth ? Exit.BadAuth : Exit.BadSniff;
				}
			}

			return Exit.BadSniff; // "nodes left" no
		}

		// what the pool hands out: the nodes in rotation, from its cursor; when none is in rotation, the one its cursor points at
		private List<int> View()
		{
			_cursor++;
			var alive = _pool.Where(i => !_outOfRotation.Contains(i)).ToList();
			if (alive.Count == 0)
				return [_pool[_cursor % _pool.Count]];

			if (s.Sticky)
			{
				_cursor = -1; // a live node resets a sticky pool's cursor
				return alive;
			}

			var start = _cursor % alive.Count;
			return alive.Skip(start).Concat(alive.Take(start)).ToList();
		}

		// "Reseed connectionpool"
		private void Reseed()
		{
			_lastUpdate = _clock;
			_refresh = true;
			if (s.SniffResult.Length == 0)
				return;

			_pool = s.SniffResult.ToList();
			_outOfRotation.Clear();
			_cursor = -1;
			_generation++;
		}

		// ---- the single node: no ping, no sniff, one more try when a pooled connection had been closed behind our back ----
		private Exit SingleNode()
		{
			for (var attempt = 0; attempt < 2; attempt++)
			{
				Call(0, CallKind.Call);
				switch (s.Answers[0])
				{
					case Answer.Ok:
						return Exit.Success;
					case Answer.ServerError when s.Allow503:
						return Exit.Success;
					case Answer.Unauthorized:
						return Exit.BadAuth;
					case Answer.InternalError or Answer.BadRequest:
						return Exit.BadResponse;
					case Answer.StaleOnce when attempt == 0:
						continue;
					case Answer.StaleOnce:
						return Exit.Success;
				}

				break;
			}

			// a failure on the only node: no retries, so "maxRetries > 0" says no
			return Elapsed >= s.MaxRetryTimeoutSeconds * 0.98 ? Exit.RetryTimeout : Exit.BadResponse;
		}

		// ---- the main diagram: select a node, ping it, call it, and on a bad answer decide whether to try the next ----
		private Exit Walk()
		{
			var attempted = 0;
			var forced = s.ForceNode is not null;
			var forcedOffered = false;
			List<int>? view = null;
			var position = 0;
			var staleSpent = new HashSet<int>();

			while (true)
			{
				int node;
				if (forced)
				{
					if (forcedOffered)
						return Ended(attempted);
					forcedOffered = true;
					node = s.ForceNode!.Value;
				}
				else
				{
					if (view is null || _refresh)
					{
						_refresh = false;
						if (Depleted(attempted))
							return Ended(attempted);
						view = View();
						position = 0;
					}

					if (position >= view.Count)
						return Ended(attempted);

					node = view[position++];
					if (Depleted(attempted))
						return Ended(attempted);
				}

				attempted++;
				var generation = _generation;

				// "stale cluster information" -> "Sniff Cluster": a failed sniff of this kind is housekeeping in the shipped transport
				if (s.SniffsAllowed && !(d.StaleCheckSkipsFirstUse && attempted == 1) && IsStale())
				{
					if (SniffCluster() is { } failed)
					{
						if (d.HousekeepingSniffFailureEndsRequest)
							return failed;
						_sniffBackedOffUntil = _clock + 60;
					}
				}

				// "needs pinging" -> "Ping" -> "HEAD /"
				if (s.PingsAllowed)
				{
					Call(node, CallKind.Ping);
					switch (s.Pings[node])
					{
						case Probe.Ok:
							break;
						case Probe.Unauthorized:
							return Exit.BadAuth; // "auth exception" yes
						default:
							if (BadResponse(node, generation) is { } ended)
								return ended;
							continue; // "retriable" yes
					}
				}

				Call(node, CallKind.Call);
				switch (Classify(s, node))
				{
					case Reply.Success:
						return Exit.Success;
					case Reply.AuthException:
						return Exit.BadAuth;
					case Reply.NotRetriable:
						return Exit.BadResponse; // "retriable" no
				}

				// a pooled connection closed behind our back is a bad response once, then the node answers
				if (s.Answers[node] == Answer.StaleOnce && !staleSpent.Add(node))
					return Exit.Success;

				if (BadResponse(node, generation) is { } stop)
					return stop;
			}
		}

		// "Bad Response" (the third diagram on the right): mark the node bad on the pool, sniff when it is set to on a failure
		private Exit? BadResponse(int node, int generation)
		{
			if (generation == _generation)
				_outOfRotation.Add(node);
			if (s.SniffOnFault && s.SniffsAllowed && SniffCluster() is { } failed && d.HousekeepingSniffFailureEndsRequest)
				return failed;

			return null;
		}

		private bool Depleted(int attempted) => attempted >= MaxRetries + 1 || Elapsed >= s.MaxRetryTimeoutSeconds * 0.98;

		// "maxretried or timeout exceeded": "timeout" -> "Retry Timeout"; "maxRetries > 0" -> "Max Retry"; no -> the bad response itself.
		// Shipped divergence, kept on purpose: the loop stops after MaxRetries + 1 attempts, but a request that runs out of nodes one attempt
		// short of that is still labelled "Max Retry" (the ported specs for a pool of dead nodes rely on it)
		private Exit Ended(int attempted) =>
			Elapsed >= s.MaxRetryTimeoutSeconds * 0.98 ? Exit.RetryTimeout : attempted >= MaxRetries && MaxRetries > 0 ? Exit.MaxRetry : Exit.BadResponse;
	}
}

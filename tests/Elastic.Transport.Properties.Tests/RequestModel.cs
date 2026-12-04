// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// What a request must do, written from the documented rules (docs/request-pipeline.md) as a small simulator, without looking at the
/// pipeline's code: it walks nodes the way the diagrams say, so a disagreement is either a bug in the transport or in this reading of it.
/// </summary>
public static class RequestModel
{
	private enum Health
	{
		Untested,
		Alive,
		Dead,
		Resurrected
	}

	private sealed class State(RequestScenario s)
	{
		public List<int> Pool = Enumerable.Range(0, s.Nodes).ToList();
		public Dictionary<int, Health> Health = Enumerable.Range(0, s.Nodes).ToDictionary(i => i, _ => RequestModel.Health.Untested);
		public List<Call> Calls = [];
		public int Cursor = -1;

		// a node that is out of rotation is out until a time, and the time it stays out grows with its consecutive failures
		public Dictionary<int, double> Until = [];
		public Dictionary<int, int> Attempts = [];

		// seconds since the pool was made; the request's own time is what has passed since it started
		public double Clock;
		public double Started;
		public double Elapsed => Clock - Started;
		public int Count;
		public bool StaleDone;
		public bool StaleBackedOff;
		public bool Cancelled;
		public bool StartupFailed;
		public int ResolvedMaxRetries;
		public bool Stale = s.StaleBefore;
		// a forced node is a node of its own, made for the request: what happens to it does not touch the pool
		public bool Forced = s.ForceNode is not null;
		// bumped when a sniff replaces the pool: what happens to a node of the old pool no longer touches the new one
		public int Generation;
	}

	private sealed class Stop : Exception;

	public static Outcome Expected(RequestScenario s) => new ModelRun(s).Request(s, 0);

	/// <summary>A pool and what it remembers between requests: which nodes are out of rotation until when, the cursor, the time.</summary>
	public sealed class ModelRun(RequestScenario first)
	{
		private readonly State _st = new(first);

		/// <summary>Another request on the same pool, <paramref name="advanceSeconds"/> after the last one finished.</summary>
		public Outcome Request(RequestScenario s, double advanceSeconds)
		{
			var st = _st;
			st.Clock += advanceSeconds;
			st.Started = st.Clock;
			st.Calls = [];
			st.Count = 0;
			st.Cancelled = false;
			st.StartupFailed = false;
			st.Forced = s.ForceNode is not null;

			// the retry budget is bound when the request starts, from the request's own value and the size of the pool then: a pool of two
			// nodes allows one retry for the whole request, whatever a sniff finds after
			st.ResolvedMaxRetries = s.ForceNode is not null ? 0 : Math.Min(s.MaxRetries ?? int.MaxValue, s.Pool == PoolKind.Single ? 0 : st.Pool.Count - 1);
			var success = false;
			try
			{
				success = Run(s, st);
			}
			catch (Stop)
			{
				// the request ended: cancelled, or a failure no other node can fix
			}

			return new Outcome(
				st.Calls,
				success,
				st.Cancelled ? "cancelled" : st.StartupFailed ? "startup sniff failed" : null,
				st.Pool.Where(i => st.Health[i] is Health.Dead or Health.Resurrected).Select(i => RequestScenario.BasePort + i).OrderBy(p => p).ToList(),
				st.Pool.Select(i => RequestScenario.BasePort + i).ToList()
			);
		}
	}

	private static bool Run(RequestScenario s, State st)
	{
		// the first request on a pool that reseeds finds the cluster first
		if (s.Reseeds && s.SniffOnStartup)
		{
			if (!Sniff(s, st))
			{
				st.StartupFailed = true; // no node could be sniffed: the request cannot start, and says so by throwing
				return false;
			}
		}

		if (s.ForceNode is null && s.Pool == PoolKind.Single)
			return SingleNode(s, st);

		return Walk(s, st);
	}

	// ---- the single-node path: no ping, no sniff, no budget; one retry for a pooled connection closed behind our back ----
	private static bool SingleNode(RequestScenario s, State st)
	{
		for (var attempt = 0; attempt < 2; attempt++)
		{
			var (outcome, stale) = CallNode(s, st, 0, singlePath: true, st.Generation);
			if (outcome == NodeResult.Success)
				return true;
			if (!(stale && attempt == 0))
				return false;
		}

		return false;
	}

	private enum NodeResult
	{
		Success,
		TryNext,
		Stop
	}

	// ---- the walk over a view of the pool ----
	private static bool Walk(RequestScenario s, State st)
	{
		var attempted = 0;
		var forced = s.ForceNode is not null;
		var views = 0;
		List<int>? view = null;
		var position = 0;
		var refresh = false;
		var forcedOffered = false;

		while (true)
		{
			int node;
			if (forced)
			{
				if (forcedOffered)
					return false;
				forcedOffered = true;
				node = s.ForceNode!.Value;
			}
			else
			{
				if (view is null)
				{
					if (views >= 100 || Depleted(s, st, attempted))
						return false;
					views++;
					view = NewView(s, st);
					position = 0;
				}
				else if (refresh)
				{
					refresh = false;
					view = null;
					continue;
				}

				if (position >= view.Count)
					return false;
				node = view[position++];
				Hand(st, node);
				if (Depleted(s, st, attempted))
					return false;
			}

			attempted++;
			var turn = Turn(s, st, node, forced, ref refresh);
			switch (turn)
			{
				case NodeResult.Success:
					return true;
				case NodeResult.Stop:
					return false;
			}
		}
	}

	// the pool hands a node that was out of rotation, and is due, out again as resurrected: it is pinged before it is used
	private static void Hand(State st, int node)
	{
		if (st.Health[node] == Health.Dead)
			st.Health[node] = Health.Resurrected;
	}

	private static bool Depleted(RequestScenario s, State st, int attempted) =>
		attempted >= st.ResolvedMaxRetries + 1 || st.Elapsed >= s.MaxRetryTimeoutSeconds * 0.98;

	// a node is in rotation when it is alive, or when the time it was taken out until has passed
	private static bool InRotation(State st, int node) => st.Health[node] is Health.Untested or Health.Alive || st.Until.GetValueOrDefault(node) <= st.Clock;

	// the alive nodes, starting where the pool's cursor says (sticky pools always start at the first)
	private static List<int> NewView(RequestScenario s, State st)
	{
		st.Cursor++;
		var alive = st.Pool.Where(i => InRotation(st, i)).ToList();
		if (alive.Count == 0)
		{
			var retry = st.Pool[st.Cursor % st.Pool.Count];
			st.Health[retry] = Health.Resurrected;
			return [retry];
		}

		if (s.Sticky)
		{
			st.Cursor = -1; // a live node resets a sticky pool's cursor
			return alive;
		}

		var start = st.Cursor % alive.Count;
		return alive.Skip(start).Concat(alive.Take(start)).ToList();
	}

	// ---- one node's turn: keep the topology fresh, make sure the node is up, call it, settle ----
	private static NodeResult Turn(RequestScenario s, State st, int node, bool forced, ref bool refresh)
	{
		var generation = st.Generation;
		if (s.Reseeds && !StaleSkip(s, st))
		{
			st.StaleDone = true;
			if (Sniff(s, st))
				refresh = true;
			else
				st.StaleBackedOff = true; // housekeeping: the request goes on, and the next sniff waits
		}

		var health = forced ? Health.Untested : st.Health.GetValueOrDefault(node, Health.Untested);
		if (s.PingEnabled && health is Health.Untested or Health.Resurrected)
		{
			Record(s, st, node, CallKind.Ping);
			switch (s.Pings[node])
			{
				case Probe.Unauthorized:
					return NodeResult.Stop;
				case Probe.Fail:
					// the transport sniffs first, and takes the node out of rotation after: the failed node is still in the pool the sniff asks
					if (s.SniffOnFault && s.Reseeds && Sniff(s, st))
						refresh = true;
					Dead(st, node, generation);
					return NodeResult.TryNext;
			}
		}

		var (result, _) = CallNode(s, st, node, singlePath: false, generation);
		if (result == NodeResult.TryNext)
		{
			Dead(st, node, generation);
			if (s.SniffOnFault && s.Reseeds && Sniff(s, st))
				refresh = true;
		}

		return result;
	}

	private static bool StaleSkip(RequestScenario s, State st) => !st.Stale || st.StaleDone || st.StaleBackedOff;

	private static (NodeResult Result, bool Stale) CallNode(RequestScenario s, State st, int node, bool singlePath, int generation)
	{
		Record(s, st, node, CallKind.Call);
		st.Clock += s.LatencySeconds[node];
		var stale = false;

		switch (s.Answers[node])
		{
			case Answer.Ok:
				Alive(st, node, generation);
				return (NodeResult.Success, false);
			case Answer.ServerError when s.Allow503:
				Alive(st, node, generation);
				return (NodeResult.Success, false);
			case Answer.Unauthorized:
				return (NodeResult.Stop, false); // wrong credentials: not the node's fault, so it stays in rotation
			case Answer.StaleOnce:
				stale = !StaleSpent(st, node);
				SpendStale(st, node);
				if (stale && singlePath)
					return (NodeResult.TryNext, true);
				if (!stale)
				{
					Alive(st, node, generation);
					return (NodeResult.Success, false);
				}
				return (NodeResult.TryNext, false);
			default:
				return (NodeResult.TryNext, false);
		}
	}

	private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<State, HashSet<int>> Spent = new();
	private static bool StaleSpent(State st, int node) => Spent.GetOrCreateValue(st).Contains(node);
	private static void SpendStale(State st, int node) => Spent.GetOrCreateValue(st).Add(node);

	private static void Alive(State st, int node, int generation)
	{
		if (!st.Forced && st.Generation == generation && st.Pool.Contains(node))
		{
			st.Health[node] = Health.Alive;
			st.Attempts[node] = 0;
		}
	}

	private static void Dead(State st, int node, int generation)
	{
		if (!st.Forced && st.Generation == generation && st.Pool.Contains(node))
		{
			var attempts = st.Attempts.GetValueOrDefault(node);
			st.Until[node] = st.Clock + Math.Min(60.0 * 2 * Math.Pow(2, attempts * 0.5 - 1), 30 * 60);
			st.Attempts[node] = attempts + 1;
			st.Health[node] = Health.Dead;
		}
	}

	private static void Record(RequestScenario s, State st, int node, CallKind kind)
	{
		st.Calls.Add(new Call(RequestScenario.BasePort + node, kind));
		if (s.CancelAtCall == ++st.Count)
		{
			st.Cancelled = true;
			throw new Stop();
		}
	}

	// ---- sniffing: ask the alive nodes, in port order, until one answers; the pool becomes what it said ----
	private static bool Sniff(RequestScenario s, State st)
	{
		var order = NewView(s, st).OrderBy(i => i).ToList();
		foreach (var node in order)
		{
			Record(s, st, node, CallKind.Sniff);
			switch (s.Sniffs[node])
			{
				case Probe.Ok:
					Reseed(s, st);
					return true;
				case Probe.Unauthorized:
					return false;
			}
		}

		return false;
	}

	private static void Reseed(RequestScenario s, State st)
	{
		st.Stale = false;
		if (s.SniffResult.Length == 0)
			return; // an empty answer is no answer: the pool keeps what it has

		st.Generation++;
		st.Pool = s.SniffResult.ToList();
		st.Health = Enumerable.Range(0, s.Nodes).ToDictionary(i => i, _ => Health.Untested);
		st.Until = [];
		st.Attempts = [];
		st.Cursor = -1;
	}
}

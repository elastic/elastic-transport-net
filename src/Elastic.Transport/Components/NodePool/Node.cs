// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Elastic.Transport.Extensions;

namespace Elastic.Transport;

/// <summary>
/// Represents an endpoint <see cref="Uri"/> with additional associated metadata on which the <see cref="ITransport{TConfiguration}"/> can act.
/// </summary>
public sealed class Node : IEquatable<Node>
{
	private HashSet<string> _featureSet = [];

	// The current NodeHealth case. Cases are immutable, so a transition is a compare-and-swap of the whole state and two
	// threads failing the same node cannot lose a failure count.
	private object _health = NodeUntested.Instance;

	/// <inheritdoc cref="Node"/>
	public Node(Uri uri, IEnumerable<string>? features = null)
	{
		// This make sures that a node can be rooted at a path to. Without the trailing slash Uri's will remove `instance` from
		// http://my-saas-provider.com/instance
		// Where this might be the user-specific path
#if NET
		if (!uri.OriginalString.EndsWith('/'))
#else
		if (!uri.OriginalString.EndsWith("/", StringComparison.Ordinal))
#endif
			uri = new Uri(uri.OriginalString + "/");
		Uri = uri;
		Features = features is IReadOnlyCollection<string> s ? s : features?.ToList().AsReadOnly() ?? EmptyReadOnly<string>.Collection;
	}

	/// <summary>
	/// A readonly collection backed by an <see cref="HashSet{T}"/> that signals what features are enabled on the node.
	/// <para> This is loosely typed as to be agnostic to what solution the transport ends up talking to </para>
	/// </summary>
	public IReadOnlyCollection<string> Features
	{
		get;
		set
		{
			field = value;
			_featureSet = [.. field];
		}
	}

	/// <summary>
	/// Settings as returned by the server, can be used in various ways later on. E.g <see cref="ITransportConfiguration.NodePredicate"/> can use it
	/// to only select certain nodes with a setting
	/// </summary>
	public IReadOnlyDictionary<string, object> Settings { get; set; } = EmptyReadOnly<string, object>.Dictionary;

	/// <summary>The id of the node defaults to null when unknown/unspecified</summary>
	public string? Id { get; internal set; }

	/// <summary>The name of the node defaults to null when unknown/unspecified</summary>
	public string? Name { get; set; }

	/// <summary> The base endpoint where the node can be reached </summary>
	public Uri Uri { get; }

	internal NodeHealth Health => HealthOf(Volatile.Read(ref _health));

	private static NodeHealth HealthOf(object? state) => state switch
	{
		NodeUntested s => s,
		NodeAlive s => s,
		NodeDead s => s,
		NodeResurrected s => s,
		_ => throw new InvalidOperationException("Node health holds an unknown state."),
	};

	/// <summary>
	/// Indicates whether the node is alive. <see cref="ITransport{TConfiguration}"/> can take nodes out of rotation by calling
	/// <see cref="MarkDead"/> on <see cref="Node"/>.
	/// </summary>
	public bool IsAlive => Health.IsAlive;

	/// <summary> When marked dead, this reflects the date that the node has to be taken out of rotation till</summary>
	public DateTimeOffset DeadUntil => Health.DeadUntil;

	/// <summary> The number of failed attempts trying to use this node resets when a node is marked alive</summary>
	public int FailedAttempts => Health.FailedAttempts;

	/// <summary> When true, this signals the transport that a ping before usage would be wise</summary>
	public bool IsResurrected => Health.IsResurrected;

	/// <summary>
	/// Returns true if the <see cref="Features"/> has <paramref name="feature"/> enabled, or NO features are known on the node.
	/// <para>The assumption being if no <see cref="Features"/> have been discovered ALL features are enabled</para>
	/// </summary>
	public bool HasFeature(string feature) => Features.Count == 0 || _featureSet.Contains(feature);

	/// <summary>
	/// Marks this node as dead and set the date (see <paramref name="until"/>) after which we want it to come back alive
	/// </summary>
	/// <param name="until">The <see cref="DateTime"/> after which this node should be considered alive again</param>
	public void MarkDead(DateTimeOffset until) => Transition(static (h, u) => h.MarkDead(u), until);

	/// <summary>
	/// A request failed on this node. A node that is already dead is left as it is: the failure is of a request that was under way when the
	/// node was taken out of rotation, and says nothing the pool does not know. Counted, it would make an outage that a few dozen concurrent
	/// requests run into a few dozen failed attempts, and the back-off (which doubles every two attempts, to 30 minutes) would keep the node
	/// out long after it was back. Only a node that fails after it was tried again (<see cref="Resurrect"/>) goes one attempt further.
	/// </summary>
	/// <returns>Whether the node went out of rotation, or further out, now.</returns>
	internal bool MarkDeadUnlessDead(DateTimeOffset until)
	{
		while (true)
		{
			var seen = Volatile.Read(ref _health);
			if (seen is NodeDead)
				return false;

			var updated = HealthOf(seen).MarkDead(until).Value!;
			if (ReferenceEquals(Interlocked.CompareExchange(ref _health, updated, seen), seen))
				return true;
		}
	}

	/// <summary> Mark the node alive explicitly </summary>
	public void MarkAlive() => Transition(static (h, _) => h.MarkAlive(), 0);

	/// <summary>Marks the node alive and returns what it was before.</summary>
	internal NodeHealth MarkAliveReturningPrevious() => Transition(static (h, _) => h.MarkAlive(), 0);

	/// <summary>The pool is handing this node out again: it should be pinged before use.</summary>
	internal void Resurrect() => Transition(static (h, _) => h.Resurrect(), 0);

	private NodeHealth Transition<TArg>(Func<NodeHealth, TArg, NodeHealth> next, TArg arg)
	{
		while (true)
		{
			var seen = Volatile.Read(ref _health);
			// computed from the state the compare-exchange checks against: the cases are shared instances, so computing from a second read
			// could apply a transition to a state that was swapped and swapped back in between
			var previous = HealthOf(seen);
			var updated = next(previous, arg).Value!;
			if (ReferenceEquals(Interlocked.CompareExchange(ref _health, updated, seen), seen))
				return previous;
		}
	}

	/// <summary>
	/// Use the nodes uri as root to create a <see cref="Uri"/> with <paramref name="path"/>
	/// </summary>
	public Uri CreatePath(string path) => new(Uri, path);

	private sealed class PathUri(string path, Uri uri)
	{
		public string Path { get; } = path;
		public Uri Uri { get; } = uri;
	}

	private PathUri? _lastPathUri;

	/// <summary>
	/// The <see cref="Uri"/> of <paramref name="pathAndQuery"/> on this node, the same instance for the same path as last time: a client
	/// that indexes sends one path (<c>/_bulk</c>) over and over to the same nodes, and building the <see cref="Uri"/> (and its string) for
	/// each request was a parse and about 110 B per request. A path that differs from the last one is built and remembered in its place.
	/// </summary>
	internal Uri UriFor(string pathAndQuery)
	{
		var last = Volatile.Read(ref _lastPathUri);
		if (last is not null && string.Equals(last.Path, pathAndQuery, StringComparison.Ordinal))
			return last.Uri;

		var uri = new Uri(Uri, pathAndQuery);

		// A Uri parses and fills its internals lazily on first use, which is not safe for two threads at once: one can see a half-filled Uri
		// (a wrong AbsolutePath, or a NullReferenceException in the getter). This one is handed to every request to this path, so it is
		// filled here, before it is published, and what is published (Volatile.Write) is whole.
		_ = uri.AbsoluteUri;
		_ = uri.PathAndQuery;
		_ = uri.IdnHost;

		Volatile.Write(ref _lastPathUri, new PathUri(pathAndQuery, uri));
		return uri;
	}

	/// <summary>
	/// Create a clone of the current node. This is used by <see cref="NodePool"/> implementations that supports reseeding the
	/// list of nodes through <see cref="NodePool.Reseed"/>
	/// </summary>
	public Node Clone() => new(Uri, Features) { Id = Id, Name = Name, Settings = Settings, _health = Volatile.Read(ref _health), };

	/// <summary> Two <see cref="Node"/>'s that point to the same <see cref="Uri"/> are considered equal</summary>
	public bool Equals(Node? other)
	{
		if (other is null)
			return false;
		if (ReferenceEquals(this, other))
			return true;

		return Uri == other.Uri;
	}

	/// <inheritdoc cref="Equals(Node)"/>
	public static bool operator ==(Node left, Node right) =>
		// ReSharper disable once MergeConditionalExpression
		left is null ? right is null : left.Equals(right);

	/// <inheritdoc cref="Equals(Node)"/>
	public static bool operator !=(Node left, Node right) => !(left == right);

	/// <inheritdoc cref="Equals(Node)"/>
	public static implicit operator Node(Uri uri) => new(uri);

	/// <inheritdoc cref="Equals(Node)"/>
	public override bool Equals(object? obj)
	{
		if (obj is null)
			return false;
		if (ReferenceEquals(this, obj))
			return true;
		if (obj.GetType() != GetType())
			return false;

		return Equals((Node)obj);
	}

	/// <summary> A nodes identify is solely based on its <see cref="Uri"/> </summary>
	public override int GetHashCode() => Uri.GetHashCode();
}

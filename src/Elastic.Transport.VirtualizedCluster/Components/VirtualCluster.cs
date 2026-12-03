// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Linq;
using Elastic.Transport.VirtualizedCluster.Products;
using Elastic.Transport.VirtualizedCluster.Providers;
using Elastic.Transport.VirtualizedCluster.Rules;

namespace Elastic.Transport.VirtualizedCluster.Components;

/// <summary>
/// A description of a cluster for tests: its nodes and the rules for how they answer API calls, pings and sniffs. Choose a node pool
/// on it (for example <see cref="StaticNodePool"/>) to get a <see cref="SealedVirtualCluster"/> to build a transport on.
/// </summary>
public class VirtualCluster
{
	/// <summary>Creates a cluster of <paramref name="nodes"/> for the product of <paramref name="productRegistration"/>.</summary>
	/// <param name="nodes">The nodes of the cluster.</param>
	/// <param name="productRegistration">Tells how the product answers pings and sniffs.</param>
	protected VirtualCluster(IEnumerable<Node> nodes, MockProductRegistration productRegistration)
	{
		ProductRegistration = productRegistration;
		InternalNodes = nodes.ToList();
	}

	/// <summary>The rules for API calls, tried in order: the first that applies and is still valid answers.</summary>
	public List<IClientCallRule> ClientCallRules { get; } = [];
	private TestableDateTimeProvider TestDateTimeProvider { get; } = new();

	/// <summary>The nodes of the cluster, which a derived cluster may change.</summary>
	protected List<Node> InternalNodes { get; }
	/// <summary>The nodes of the cluster.</summary>
	public IReadOnlyList<Node> Nodes => InternalNodes;
	/// <summary>The rules for pings, tried in order.</summary>
	public List<IRule> PingingRules { get; } = [];

	/// <summary>The rules for sniffs, tried in order.</summary>
	public List<ISniffRule> SniffingRules { get; } = [];
	internal string PublishAddressOverride { get; private set; }

	internal bool SniffShouldReturnFqnd { get; private set; }
	internal string ElasticsearchVersion { get; private set; } = "7.0.0";

	/// <summary>Tells how the product answers pings and sniffs.</summary>
	public MockProductRegistration ProductRegistration { get; }

	/// <summary>Sniff responses give fully qualified domain names.</summary>
	/// <returns>This cluster.</returns>
	public VirtualCluster SniffShouldReturnFqdn()
	{
		SniffShouldReturnFqnd = true;
		return this;
	}

	/// <summary>Sniff responses report this version of the product.</summary>
	/// <param name="version">The version, such as <c>8.0.0</c>.</param>
	/// <returns>This cluster.</returns>
	public VirtualCluster SniffElasticsearchVersionNumber(string version)
	{
		ElasticsearchVersion = version;
		return this;
	}

	/// <summary>Sniff responses use this host instead of the address of the node.</summary>
	/// <param name="publishHost">The host to publish.</param>
	/// <returns>This cluster.</returns>
	public VirtualCluster PublishAddress(string publishHost)
	{
		PublishAddressOverride = publishHost;
		return this;
	}

	/// <summary>Adds a rule for pings.</summary>
	/// <param name="selector">Describes the rule.</param>
	/// <returns>This cluster.</returns>
	public VirtualCluster Ping(Func<PingRule, IRule> selector)
	{
		PingingRules.Add(selector(new PingRule()));
		return this;
	}

	/// <summary>Adds a rule for sniffs.</summary>
	/// <param name="selector">Describes the rule.</param>
	/// <returns>This cluster.</returns>
	public VirtualCluster Sniff(Func<SniffRule, ISniffRule> selector)
	{
		SniffingRules.Add(selector(new SniffRule()));
		return this;
	}

	/// <summary>Adds a rule for API calls.</summary>
	/// <param name="selector">Describes the rule.</param>
	/// <returns>This cluster.</returns>
	public VirtualCluster ClientCalls(Func<ClientCallRule, IClientCallRule> selector)
	{
		ClientCallRules.Add(selector(new ClientCallRule()));
		return this;
	}

	/// <summary>Uses a <see cref="SingleNodePool"/> on the first node.</summary>
	/// <param name="seedNodesSelector">Chooses or reorders the nodes to start from; by default all of them.</param>
	/// <returns>The cluster, ready to have its settings chosen.</returns>
	public SealedVirtualCluster SingleNodeConnection(Func<IList<Node>, IEnumerable<Node>> seedNodesSelector = null)
	{
		var nodes = seedNodesSelector?.Invoke(InternalNodes) ?? InternalNodes;
		return new SealedVirtualCluster(
			this,
			new SingleNodePool(nodes.First().Uri) { DateTimeProvider = TestDateTimeProvider },
			TestDateTimeProvider,
			ProductRegistration
		);
	}

	/// <summary>Uses a <see cref="Elastic.Transport.StaticNodePool"/>, without randomizing the order of the nodes.</summary>
	/// <param name="seedNodesSelector">Chooses or reorders the nodes to start from; by default all of them.</param>
	/// <returns>The cluster, ready to have its settings chosen.</returns>
	public SealedVirtualCluster StaticNodePool(Func<IList<Node>, IEnumerable<Node>> seedNodesSelector = null)
	{
		var nodes = seedNodesSelector?.Invoke(InternalNodes) ?? InternalNodes;
		var dateTimeProvider = TestDateTimeProvider;
		var nodePool = new StaticNodePool(nodes, false) { DateTimeProvider = dateTimeProvider };
		return new SealedVirtualCluster(this, nodePool, TestDateTimeProvider, ProductRegistration);
	}

	/// <summary>Uses a <see cref="Elastic.Transport.SniffingNodePool"/>, without randomizing the order of the nodes.</summary>
	/// <param name="seedNodesSelector">Chooses or reorders the nodes to start from; by default all of them.</param>
	/// <returns>The cluster, ready to have its settings chosen.</returns>
	public SealedVirtualCluster SniffingNodePool(Func<IList<Node>, IEnumerable<Node>> seedNodesSelector = null)
	{
		var nodes = seedNodesSelector?.Invoke(InternalNodes) ?? InternalNodes;
		return new SealedVirtualCluster(
			this,
			new SniffingNodePool(nodes, false) { DateTimeProvider = TestDateTimeProvider },
			TestDateTimeProvider,
			ProductRegistration
		);
	}

	/// <summary>Uses a <see cref="Elastic.Transport.StickyNodePool"/>.</summary>
	/// <param name="seedNodesSelector">Chooses or reorders the nodes to start from; by default all of them.</param>
	/// <returns>The cluster, ready to have its settings chosen.</returns>
	public SealedVirtualCluster StickyNodePool(Func<IList<Node>, IEnumerable<Node>> seedNodesSelector = null)
	{
		var nodes = seedNodesSelector?.Invoke(InternalNodes) ?? InternalNodes;
		return new SealedVirtualCluster(this, new StickyNodePool(nodes) { DateTimeProvider = TestDateTimeProvider }, TestDateTimeProvider, ProductRegistration);
	}

	/// <summary>Uses a <see cref="Elastic.Transport.StickySniffingNodePool"/>.</summary>
	/// <param name="sorter">Scores the nodes; by default the pool's own.</param>
	/// <param name="seedNodesSelector">Chooses or reorders the nodes to start from; by default all of them.</param>
	/// <returns>The cluster, ready to have its settings chosen.</returns>
	public SealedVirtualCluster StickySniffingNodePool(Func<Node, float> sorter = null, Func<IList<Node>, IEnumerable<Node>> seedNodesSelector = null)
	{
		var nodes = seedNodesSelector?.Invoke(InternalNodes) ?? InternalNodes;
		return new SealedVirtualCluster(
			this,
			new StickySniffingNodePool(nodes, sorter) { DateTimeProvider = TestDateTimeProvider },
			TestDateTimeProvider,
			ProductRegistration
		);
	}
}

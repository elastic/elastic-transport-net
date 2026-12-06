// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using AwesomeAssertions;
using Elastic.Transport.VirtualizedCluster;
using Elastic.Transport.VirtualizedCluster.Audit;
using Elastic.Transport.VirtualizedCluster.Rules;
using static Elastic.Transport.Diagnostics.Auditing.AuditEvent;
using static Elastic.Transport.VirtualizedCluster.Rules.TimesHelper;

namespace Elastic.Transport.Tests;

/// <summary>A node going out of rotation, and coming back, is reported to <c>OnNodeStateChanged</c> as it happens, once each.</summary>
public class NodeStateChangedTests
{
	[Test]
	public async Task ANodeThatFailsAndComesBackIsReportedDeadThenRecovered()
	{
		// the auditor makes a cluster for the synchronous path and one for the asynchronous path: each has its own record of what was reported
		var all = new ConcurrentBag<ConcurrentQueue<NodeStateChange>>();
		var audit = new Auditor(
			() =>
			{
				var changes = new ConcurrentQueue<NodeStateChange>();
				all.Add(changes);
				return Virtual
				.Elasticsearch
				.Bootstrap(3)
				.ClientCalls(r => r.SucceedAlways())
				.ClientCalls(r => r.OnPort(9202).Fails(Once))
				.Ping(p => p.SucceedAlways())
				.StaticNodePool()
				.Settings(s => s.OnNodeStateChanged(changes.Enqueue));
			}
		);

		// healthy nodes are not news
		audit = await audit.TraceCalls(
			new ClientCall { { PingSuccess, 9200 }, { HealthyResponse, 9200 } },
			new ClientCall { { PingSuccess, 9201 }, { HealthyResponse, 9201 } }
		);
		foreach (var changes in all)
			_ = changes.Should().BeEmpty();

		audit = await audit.TraceCalls(new ClientCall { { PingSuccess, 9202 }, { BadRequest, 9202 }, { HealthyResponse, 9200 } });

		foreach (var changes in all)
		{
			var dead = changes.Should().ContainSingle().Which;
			_ = dead.Kind.Should().Be(NodeStateChangeKind.MarkedDead);
			_ = dead.Node.Uri.Port.Should().Be(9202);
			_ = dead.FailedAttempts.Should().Be(1);
			_ = dead.DeadUntil.Should().BeAfter(DateTimeOffset.UtcNow);
		}

		audit.ChangeTime(d => d.AddMinutes(20));
		audit = await audit.TraceCalls(
			new ClientCall { { HealthyResponse, 9200 } },
			new ClientCall { { HealthyResponse, 9201 } },
			new ClientCall { { Resurrection, 9202 }, { PingSuccess, 9202 }, { HealthyResponse, 9202 } }
		);

		_ = all.Should().HaveCount(2);
		foreach (var changes in all)
		{
			_ = changes.Select(c => (c.Kind, c.Node.Uri.Port)).Should().Equal((NodeStateChangeKind.MarkedDead, 9202), (NodeStateChangeKind.Recovered, 9202));
			var recovered = changes.Last();
			_ = recovered.DeadUntil.Should().BeNull();
			_ = recovered.FailedAttempts.Should().Be(1);
		}
	}

	[Test]
	public async Task ACallbackThatThrowsDoesNotFailTheRequest()
	{
		var audit = new Auditor(
			() => Virtual
				.Elasticsearch
				.Bootstrap(2)
				.ClientCalls(r => r.SucceedAlways())
				.ClientCalls(r => r.OnPort(9201).FailAlways())
				.Ping(p => p.SucceedAlways())
				.StaticNodePool()
				.Settings(s => s.OnNodeStateChanged(_ => throw new InvalidOperationException("broken callback")))
		);

		_ = await audit.TraceCalls(
			new ClientCall { { PingSuccess, 9200 }, { HealthyResponse, 9200 } },
			new ClientCall { { PingSuccess, 9201 }, { BadRequest, 9201 }, { HealthyResponse, 9200 } }
		);
	}
}

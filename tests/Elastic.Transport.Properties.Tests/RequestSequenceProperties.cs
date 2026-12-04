// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System.Linq;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// State across requests: several requests one after another on one transport, with the answers of the nodes changing between them and
/// the clock moving. What a pool remembers (a failed node is out of rotation for a time that grows with its failures, and comes back
/// resurrected, to be pinged; the cursor; a success resets the failures; when it last learnt how the cluster is, and the pause after a
/// failed sniff of a stale cluster; whether it was sniffed on start-up) is compared with the reference model request by request.
/// </summary>
public class RequestSequenceProperties
{
	private static readonly int[] Advances = [0, 1, 30, 61, 90, 200, 2000, 4000];

	private sealed record Sequence(PoolKind Pool, bool Ping, bool SniffStartup, bool SniffFault, RequestScenario[] Steps, int[] Advance)
	{
		public override string ToString() =>
			$"{Pool} ping={Ping} sniffStartup={SniffStartup} sniffFault={SniffFault} " + string.Join(
				" | ",
				Steps.Select(
					(s, i) =>
						$"+{Advance[i]}s [{string.Join(",", s.Answers.Select((a, n) => $"{a}/ping:{s.Pings[n]}/sniff:{s.Sniffs[n]}"))}] sniffResult=[{string.Join(",", s.SniffResult)}] retries={s.MaxRetries?.ToString() ?? "default"}"
				)
			);
	}

	private static readonly Gen<Answer> AnAnswer = Gen.Frequency(
		(6, Gen.Const(Answer.Ok)),
		(4, Gen.Const(Answer.ServerError)),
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

	private static readonly Gen<Sequence> Generator = from pool in Gen.Enum<PoolKind>()
													  from reseeds in Gen.Const(pool is PoolKind.Sniffing or PoolKind.StickySniffing)
													  from nodes in pool == PoolKind.Single ? Gen.Const(1) : Gen.Int[2, 5]
													  from ping in Gen.Bool
													  from sniffStartup in reseeds ? Gen.Bool : Gen.Const(false)
													  from sniffFault in reseeds ? Gen.Bool : Gen.Const(false)
													  from steps in Gen.Int[2, 7]
													  from advance in Gen.Int[0, Advances.Length - 1].Select(i => Advances[i]).Array[steps]
													  from answers in AnAnswer.Array[nodes].Array[steps]
													  from pings in AProbe.Array[nodes].Array[steps]
													  from sniffs in AProbe.Array[nodes].Array[steps]
													  from results in Gen.Int[0, nodes - 1].Array[0, nodes].Select(a => a.Distinct().ToArray()).Array[steps]
													  from retries in Gen.Frequency((4, Gen.Const(-1)), (1, Gen.Int[0, 4])).Array[steps]
													  select new Sequence(
		pool,
		ping,
		sniffStartup,
		sniffFault,
		Enumerable
			.Range(0, steps)
			.Select(
				i => new RequestScenario(
					pool,
					answers[i],
					pings[i],
					sniffs[i],
					results[i],
					ping,
					sniffStartup,
					sniffFault,
					false,
					retries[i] < 0 ? null : retries[i],
					null,
					false,
					new int[nodes],
					60,
					null
				)
			)
			.ToArray(),
		advance
	);

	private static void Agrees(Sequence q, bool isAsync)
	{
		var actual = ScenarioRunner.RunSequence(q.Pool, q.Ping, q.SniffStartup, q.SniffFault, q.Steps, q.Advance, isAsync);
		var model = new RequestModel.ModelRun(q.Steps[0]);
		var history = "";
		for (var i = 0; i < q.Steps.Length; i++)
		{
			var expected = model.Request(q.Steps[i], q.Advance[i]);
			history +=
				$"\n  request {i + 1} (+{q.Advance[i]}s) answers=[{string.Join(",", q.Steps[i].Answers)}] pings=[{string.Join(",", q.Steps[i].Pings)}] sniffs=[{string.Join(",", q.Steps[i].Sniffs)}] result=[{string.Join(",", q.Steps[i].SniffResult)}]\n     expected: {expected}\n     actual:   {actual[i]}";
			var where = $"request {i + 1} of {q}{history}";

			_ = actual[i].Calls.Should().Equal(expected.Calls, $"the calls made, {(isAsync ? "async" : "sync")}, {where}");
			_ = actual[i].Success.Should().Be(expected.Success, $"success, {where}");
			_ = actual[i].DeadPorts.Should().Equal(expected.DeadPorts, $"the nodes out of rotation, {where}");
			_ = actual[i].PoolPorts.Should().Equal(expected.PoolPorts, $"the pool afterwards, {where}");
			_ = (actual[i].Thrown is not null).Should().Be(expected.Thrown is not null, $"whether it threw, {where}");
		}
	}

	[Test]
	public void ARequestSeesWhatEarlierRequestsLeftInThePool() =>
		Generator.Sample(
			q =>
			{
				Agrees(q, isAsync: false);
				Agrees(q, isAsync: true);
			},
			iter: 400,
			threads: 1
		);
}

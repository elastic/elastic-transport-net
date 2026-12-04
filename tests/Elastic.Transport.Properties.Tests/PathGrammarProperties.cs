// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Text;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// DynamicResponse and JsonResponse read the same path syntax over the same body, so they must agree on all of it: arrays, the
/// positional segments (<c>_first_</c>, <c>_last_</c>, <c>[N]</c>, <c>[first()]</c>), <c>_arbitrary_key_</c>, numeric segments, and
/// paths that lead nowhere. <see cref="DynamicResponseProperties"/> covers scalars and nested objects only.
/// </summary>
public class PathGrammarProperties
{
	private static readonly string[] Keys = ["a", "b", "c", "n"];
	private static readonly string[] Positions = ["_first_", "_last_", "[0]", "[1]", "[9]", "[first()]", "[last()]"];

	private static readonly Gen<string> Scalar = Gen.OneOf(
		Gen.Int[-5, 5].Select(i => i.ToString()),
		Gen.Bool.Select(b => b ? "true" : "false"),
		Gen.Const("null"),
		Gen.Char.AlphaNumeric.Array[0, 4].Select(c => "\"" + new string(c) + "\"")
	);

	private static Gen<string> Node(int depth) =>
		depth == 0
			? Scalar
			: Gen.Frequency(
				(3, Scalar),
				(3, Node(depth - 1).Array[0, 3].Select(v => "[" + string.Join(",", v) + "]")),
				(4, Gen
					.Select(Gen.Int[0, Keys.Length - 1], Node(depth - 1))
					.Array[0, 4]
					.Select(
						pairs => "{" + string.Join(",", pairs.GroupBy(p => p.Item1).Select(g => g.First()).Select(p => $"\"{Keys[p.Item1]}\":{p.Item2}")) + "}"
					))
			);

	private static readonly string[] Segments =
	[
		"a",
		"b",
		"c",
		"n",
		"_first_",
		"_last_",
		"[0]",
		"[1]",
		"[9]",
		"[-1]",
		"0",
		"1",
		"7",
		"-1",
		"_arbitrary_key_",
		"[first()]",
		"[last()]",
		"zz"
	];

	/// <summary>Any path of the grammar, whether or not it leads anywhere: both response types read the same value, or both read nothing.</summary>
	private static readonly Gen<string> Path = Gen.Int[0, Segments.Length - 1].Select(i => Segments[i]).Array[1, 4].Select(s => string.Join(".", s));

	private static (DynamicResponse Dynamic, JsonResponse Json) Both(string body)
	{
		using var settings = new TransportConfiguration(
			new SingleNodePool(new Uri("http://localhost:9200")),
			new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(body))
		);
		var transport = new DistributedTransport(settings);
		return (transport.Get<DynamicResponse>("/"), transport.Get<JsonResponse>("/"));
	}

	[Test]
	public void BothResponseTypesAgreeOnEveryPathOfTheGrammar() =>
		Gen.Select(Node(3).Where(n => n.StartsWith('{')), Path).Sample(
			(body, path) =>
			{
				var (dynamic, json) = Both(body);
				var because = $"path '{path}' over {body}";

				_ = dynamic.Get<string>(path).Should().Be(json.Get<string>(path), because + " as string");
				_ = dynamic.Get<int>(path).Should().Be(json.Get<int>(path), because + " as int");
				_ = dynamic.Get<bool>(path).Should().Be(json.Get<bool>(path), because + " as bool");
			},
			iter: 5_000
		);
}

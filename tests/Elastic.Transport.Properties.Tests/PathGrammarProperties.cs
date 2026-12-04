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
		Gen.Char.AlphaNumeric.Array[0, 4].Select(c => "\"" + new string(c) + "\""));

	private static Gen<string> Node(int depth) =>
		depth == 0
			? Scalar
			: Gen.Frequency(
				(3, Scalar),
				(3, Node(depth - 1).Array[0, 3].Select(v => "[" + string.Join(",", v) + "]")),
				(4, Gen.Select(Gen.Int[0, Keys.Length - 1], Node(depth - 1)).Array[0, 4]
					.Select(pairs => "{" + string.Join(",", pairs.GroupBy(p => p.Item1).Select(g => g.First()).Select(p => $"\"{Keys[p.Item1]}\":{p.Item2}")) + "}")));

	/// <summary>
	/// A path walked through the body, one decision per step: on an object a key it has, a key it does not, or <c>_arbitrary_key_</c>;
	/// on an array a position, in range or not. Only what both response types define: a position on an object, or a key on an array,
	/// is read differently by the two (see the pull request).
	/// </summary>
	private static (string Path, System.Text.Json.Nodes.JsonNode? Target) PathThrough(System.Text.Json.Nodes.JsonNode? node, int[] decisions)
	{
		var segments = new System.Collections.Generic.List<string>();
		foreach (var d in decisions)
		{
			string segment;
			switch (node)
			{
				case System.Text.Json.Nodes.JsonObject o:
					var options = o.Select(kv => kv.Key).Concat(["zz", "_arbitrary_key_"]).ToArray();
					segment = options[d % options.Length];
					node = segment is "zz" ? null : segment is "_arbitrary_key_" ? o.FirstOrDefault().Value : o[segment];
					break;
				case System.Text.Json.Nodes.JsonArray a:
					segment = Positions[d % Positions.Length];
					node = segment switch
					{
						"_first_" or "[0]" or "[first()]" => a.Count > 0 ? a[0] : null,
						"_last_" or "[last()]" => a.Count > 0 ? a[a.Count - 1] : null,
						"[1]" => a.Count > 1 ? a[1] : null,
						_ => null
					};
					break;
				default:
					return (string.Join(".", segments), node);
			}
			segments.Add(segment);
		}
		return (string.Join(".", segments), node);
	}

	private static (DynamicResponse Dynamic, JsonResponse Json) Both(string body)
	{
		using var settings = new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(body)));
		var transport = new DistributedTransport(settings);
		return (transport.Get<DynamicResponse>("/"), transport.Get<JsonResponse>("/"));
	}

	[Test]
	public void BothResponseTypesAgreeOnEveryPathBothDefine() =>
		Gen.Select(Node(3).Where(n => n.StartsWith('{')), Gen.Int[0, 1000].Array[1, 4]).Sample((body, decisions) =>
		{
			var (path, target) = PathThrough(System.Text.Json.Nodes.JsonNode.Parse(body), decisions);
			var (dynamic, json) = Both(body);
			var because = $"path '{path}' over {body}";

			// Each read is as the value's own type. Reading a number or a bool as a string is coerced by JsonResponse and not by
			// DynamicResponse (see the pull request), and a position on an object is read differently too: neither is asserted here.
			switch (target)
			{
				case null: // null, or nothing at the path: every type reads its default
					_ = dynamic.Get<string>(path).Should().Be(json.Get<string>(path), because);
					_ = dynamic.Get<int>(path).Should().Be(json.Get<int>(path), because);
					_ = dynamic.Get<bool>(path).Should().Be(json.Get<bool>(path), because);
					break;
				case System.Text.Json.Nodes.JsonValue v when v.TryGetValue<string>(out _):
					_ = dynamic.Get<string>(path).Should().Be(json.Get<string>(path), because + " as string");
					break;
				case System.Text.Json.Nodes.JsonValue v when v.TryGetValue<bool>(out _):
					_ = dynamic.Get<bool>(path).Should().Be(json.Get<bool>(path), because + " as bool");
					break;
				case System.Text.Json.Nodes.JsonValue:
					_ = dynamic.Get<int>(path).Should().Be(json.Get<int>(path), because + " as int");
					break;
			}
		}, iter: 3_000);
}

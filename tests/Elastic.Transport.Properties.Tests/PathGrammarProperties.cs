// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Linq;
using System.Globalization;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// <c>JsonResponse.Get&lt;T&gt;(path)</c> against a reader written separately over <see cref="JsonElement"/>: arrays, the positional
/// segments (<c>_first_</c>, <c>_last_</c>, <c>[N]</c>, <c>[first()]</c>), <c>_arbitrary_key_</c>, numeric segments, and paths that lead
/// nowhere. A path that leads to nothing, to a null, or to an object or an array reads as the default of the type.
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

	private static JsonElement? Step(JsonElement current, string key, bool isLast, out string? keyName)
	{
		keyName = null;
		if (key == "_arbitrary_key_")
		{
			if (current.ValueKind != JsonValueKind.Object)
				return null;
			foreach (var property in current.EnumerateObject())
			{
				if (isLast)
					keyName = property.Name;
				return property.Value;
			}
			return null;
		}

		if (key is "_first_" or "[first()]")
			return current.ValueKind == JsonValueKind.Array && current.GetArrayLength() > 0 ? current[0] : null;

		if (key is "_last_" or "[last()]")
			return current.ValueKind == JsonValueKind.Array && current.GetArrayLength() > 0 ? current[current.GetArrayLength() - 1] : null;

		var bracket = key.Length > 2 && key[0] == '[' && key[^1] == ']';
		if (bracket && int.TryParse(key.AsSpan(1, key.Length - 2), NumberStyles.Integer, CultureInfo.CurrentCulture, out var inBrackets))
			return current.ValueKind == JsonValueKind.Array && inBrackets >= 0 && inBrackets < current.GetArrayLength() ? current[inBrackets] : null;

		if (int.TryParse(key, NumberStyles.Integer, CultureInfo.CurrentCulture, out var index))
		{
			if (current.ValueKind == JsonValueKind.Array)
				return index >= 0 && index < current.GetArrayLength() ? current[index] : null;
			return current.ValueKind == JsonValueKind.Object && current.TryGetProperty(key, out var numbered) ? numbered : null;
		}

		return current.ValueKind == JsonValueKind.Object && current.TryGetProperty(key, out var value) ? value : null;
	}

	/// <summary>The element a path leads to (or the name of the first key, for <c>_arbitrary_key_</c> last), null when it leads nowhere or to a null.</summary>
	private static (JsonElement? Element, string? KeyName) Read(string body, string path)
	{
		using var document = JsonDocument.Parse(body);
		JsonElement? current = document.RootElement.Clone();
		string? keyName = null;
		var segments = path.Split('.');
		for (var i = 0; i < segments.Length; i++)
		{
			if (current is null || current.Value.ValueKind == JsonValueKind.Null)
				return (null, null);
			current = Step(current.Value, segments[i], i == segments.Length - 1, out keyName);
		}
		if (keyName is not null)
			return (current, keyName);
		return current is null or { ValueKind: JsonValueKind.Null } ? (null, null) : (current, null);
	}

	private static JsonResponse Json(string body)
	{
		using var settings = new TransportConfiguration(
			new SingleNodePool(new Uri("http://localhost:9200")),
			new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(body))
		);
		return new DistributedTransport(settings).Get<JsonResponse>("/");
	}

	private static string? ExpectedString(string body, string path)
	{
		var (element, keyName) = Read(body, path);
		if (keyName is not null)
			return keyName;
		return element?.ValueKind switch
		{
			JsonValueKind.String => element.Value.GetString(),
			JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => element.Value.GetRawText(),
			_ => null
		};
	}

	private static int ExpectedInt(string body, string path)
	{
		var (element, keyName) = Read(body, path);
		var text = keyName ?? (element?.ValueKind is JsonValueKind.String or JsonValueKind.Number ? element.Value.ToString() : null);
		if (keyName is not null)
			return int.TryParse(keyName, out var fromKey) ? fromKey : 0;
		return element?.ValueKind switch
		{
			JsonValueKind.Number => element.Value.TryGetInt32(out var i) ? i : 0,
			JsonValueKind.String => int.TryParse(text, out var parsed) ? parsed : 0,
			_ => 0
		};
	}

	private static bool ExpectedBool(string body, string path)
	{
		var (element, keyName) = Read(body, path);
		return keyName is null && element?.ValueKind == JsonValueKind.True;
	}

	[Test]
	public void TheResponseReadsEveryPathOfTheGrammarAsTheReaderDoes() =>
		Gen.Select(Node(3).Where(n => n.StartsWith('{')), Path).Sample(
			(body, path) =>
			{
				var json = Json(body);
				var because = $"path '{path}' over {body}";

				_ = json.Get<string>(path).Should().Be(ExpectedString(body, path), because + " as string");
				_ = json.Get<int>(path).Should().Be(ExpectedInt(body, path), because + " as int");
				_ = json.Get<bool>(path).Should().Be(ExpectedBool(body, path), because + " as bool");
			},
			iter: 5_000
		);
}

// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.Linq;
using System.Text;
using AwesomeAssertions;
using CsCheck;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// An error response is whatever a server, a proxy or a load balancer sends back: shaped as Elasticsearch's errors are, or not. Reading
/// it must never throw, or one odd body turns a 502 into an exception from inside the transport.
/// </summary>
public class ErrorBodyProperties
{
	private static readonly string[] Keys =
	[
		"error",
		"status",
		"type",
		"reason",
		"caused_by",
		"root_cause",
		"stack_trace",
		"header",
		"suppressed",
		"x",
		"additional"
	];

	private static readonly Gen<string> Scalar = Gen.OneOf(
		Gen.Const("null"),
		Gen.Const("true"),
		Gen.Int.Select(i => i.ToString()),
		Gen.Double.Select(d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)),
		Gen.Char.AlphaNumeric.Array[0, 6].Select(c => "\"" + new string(c) + "\""),
		Gen.Const("\"\\u00e9\\n\\\"\"")
	);

	// JSON text, not a node tree: a tree cannot hold the same key twice, and a server can send it.
	private static Gen<string> Value(int depth) =>
		depth == 0 ? Scalar : Gen.Frequency((4, Scalar), (2, Value(depth - 1).Array[0, 3].Select(v => "[" + string.Join(",", v) + "]")), (4, Object(depth - 1)));

	private static Gen<string> Object(int depth) =>
		Gen
			.Select(Gen.Int[0, Keys.Length - 1].Select(i => Keys[i]), Value(depth))
			.Array[0, 5]
			.Select(pairs => "{" + string.Join(",", pairs.Select(p => $"\"{p.Item1}\":{p.Item2}")) + "}");

	private static readonly Gen<string> Body = Gen.Frequency(
		(6, Object(3)),
		(1, Value(2)),
		(1, Gen.Char.AlphaNumeric.Array[0, 20].Select(c => new string(c))), // not JSON at all
		(1, Gen.Const(""))
	);

	[Test]
	public void ReadingAnErrorBodyNeverThrowsWhateverItHolds()
	{
		using var config = new TransportConfiguration(
			new Uri("http://localhost:9200"),
			new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
		);
		var bound = new BoundConfiguration(config);
		var registration = new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration));

		Body.Sample(
			body =>
			{
				using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
				var read = () => registration.TryExtractError(bound, stream);
				_ = read.Should().NotThrow($"the body was: {body}");
			},
			iter: 20_000
		);
	}
}

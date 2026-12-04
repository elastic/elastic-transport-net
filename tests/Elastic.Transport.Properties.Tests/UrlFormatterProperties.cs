// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>What the URL formatter writes into a query string has to mean what was passed in.</summary>
public class UrlFormatterProperties
{
	private static readonly ITransportConfiguration Config = new TransportConfiguration();

	private static long ParseMilliseconds(string s)
	{
		var unit = s.EndsWith("ms", StringComparison.Ordinal) ? "ms" : s[^1].ToString();
		var number = long.Parse(s[..^unit.Length], NumberStyles.None, CultureInfo.InvariantCulture); // whole numbers only
		return unit switch
		{
			"ms" => number,
			"s" => number * 1000,
			"m" => number * 60_000,
			"h" => number * 3_600_000,
			"d" => number * 86_400_000,
			_ => throw new InvalidOperationException($"'{unit}' is not an Elasticsearch time unit")
		};
	}

	/// <summary>The time written is the time given: parsing the string back gives the same number of milliseconds.</summary>
	[Test]
	public void ATimeSpanRoundTripsThroughItsTimeUnit() =>
		Gen.Long[0, 40L * 86_400_000].Sample(
			ms =>
			{
				var written = UrlFormatter.CreateString(TimeSpan.FromMilliseconds(ms), Config);
				_ = ParseMilliseconds(written).Should().Be(ms, $"'{written}' is how {ms} ms was written");
			},
			iter: 20_000
		);

	/// <summary>Every unit it picks is one Elasticsearch has: there is no week.</summary>
	[Test]
	public void OnlyElasticsearchTimeUnitsAreWritten() =>
		Gen.Long[0, 400L * 86_400_000].Sample(
			ms => _ = UrlFormatter.CreateString(TimeSpan.FromMilliseconds(ms), Config).Should().MatchRegex("^[0-9]+(ms|s|m|h|d)$"),
			iter: 20_000
		);

	/// <summary>A collection is its elements joined with commas, whatever the elements are, including empty ones.</summary>
	[Test]
	public void ACollectionIsItsElementsJoinedWithCommas() =>
		Gen
			.Char
			.AlphaNumeric
			.Array[0, 4]
			.Select(c => new string(c))
			.List[0, 6]
			.Sample(
				items =>
				{
					var expected = string.Join(",", items);
					_ = UrlFormatter.CreateString(items.ToArray(), Config).Should().Be(expected, "an array");
					_ = UrlFormatter.CreateString(items, Config).Should().Be(expected, "a list");
					_ = UrlFormatter.CreateString(items.Select(x => x), Config).Should().Be(expected, "an enumerable");
				},
				iter: 5_000
			);
}

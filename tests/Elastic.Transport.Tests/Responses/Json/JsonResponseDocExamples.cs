// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;

namespace Elastic.Transport.Tests.Responses.Json;

/// <summary>The examples of docs/usage/json-response.md, run: if one of them stops being true, this fails.</summary>
public class JsonResponseDocExamples
{
	private const string Search = """
		{
		  "took": 7,
		  "timed_out": false,
		  "hits": {
		    "total": { "value": 2, "relation": "eq" },
		    "max_score": 1.5,
		    "hits": [
		      { "_id": "1", "_score": 1.5, "_source": { "title": "hello", "tags": ["a", "b"], "created": "2024-05-01T10:00:00Z", "views": "42" } },
		      { "_id": "2", "_score": 0.5, "_source": { "title": "world", "tags": [], "meta": { "my.dotted.key": 7 } } }
		    ]
		  },
		  "my-index": { "mappings": { "properties": { "title": { "type": "text" } } } }
		}
		""";

	private static JsonResponse Response()
	{
		var transport = new DistributedTransport(
			new TransportConfiguration(new SingleNodePool(new Uri("http://localhost:9200")), new InMemoryRequestInvoker(Encoding.UTF8.GetBytes(Search)))
		);
		return transport.Get<JsonResponse>("/my-index/_search?q=title:hello");
	}

	[Test]
	public void PathsAreDotSeparatedKeys()
	{
		var response = Response();

		_ = response.Get<int>("hits.total.value").Should().Be(2);
		_ = response.Get<string>("hits.total.relation").Should().Be("eq");
		_ = response.Get<bool>("timed_out").Should().BeFalse();
		_ = response.Get<double>("hits.max_score").Should().Be(1.5);
	}

	[Test]
	public void ArraysAreReadByPosition()
	{
		var response = Response();

		_ = response.Get<string>("hits.hits.[0]._id").Should().Be("1");
		_ = response.Get<string>("hits.hits.0._id").Should().Be("1");
		_ = response.Get<string>("hits.hits.[first()]._source.title").Should().Be("hello");
		_ = response.Get<string>("hits.hits._first_._source.title").Should().Be("hello");
		_ = response.Get<string>("hits.hits.[last()]._source.title").Should().Be("world");
		_ = response.Get<string>("hits.hits._last_._id").Should().Be("2");
		_ = response.Get<string>("hits.hits.[0]._source.tags.[1]").Should().Be("b");
	}

	[Test]
	public void AnArbitraryKeyIsTheFirstKeyAtThatLevel()
	{
		var response = Response();

		_ = response.Get<string>("my-index.mappings.properties._arbitrary_key_.type").Should().Be("text");
		_ = response.Get<string>("my-index.mappings.properties._arbitrary_key_").Should().Be("title", "as the last segment it is the name of the key");
	}

	[Test]
	public void ADotInAKeyIsEscapedWithABackslash()
	{
		var response = Response();

		_ = response.Get<int>(@"hits.hits.[1]._source.meta.my\.dotted\.key").Should().Be(7);
	}

	[Test]
	public void APathThatLeadsNowhereIsTheDefault()
	{
		var response = Response();

		_ = response.Get<string>("hits.nothing.here").Should().BeNull();
		_ = response.Get<int>("hits.nothing.here").Should().Be(0);
		_ = response.Get<string>("hits.hits.[9]._id").Should().BeNull();
		_ = response.Get<string>("hits.hits.[1]._source.tags.[first()]").Should().BeNull("the array is empty");
		_ = response.Get<string>("hits.hits.[1]._source.created").Should().BeNull();
	}

	[Test]
	public void ValuesAreConvertedToWhatIsAsked()
	{
		var response = Response();

		_ = response.Get<int>("hits.hits.[0]._source.views").Should().Be(42, "a string that holds an integer is parsed");
		_ = response.Get<string>("took").Should().Be("7", "a number or a bool read as a string is its JSON text");
		_ = response.Get<DateTimeOffset>("hits.hits.[0]._source.created").Should().Be(new DateTimeOffset(2024, 5, 1, 10, 0, 0, TimeSpan.Zero));
	}

	[Test]
	public void AnObjectOrAnArrayIsReadAsAJsonNode()
	{
		var response = Response();

		var hits = response.Get<JsonNode>("hits.hits")!;
		_ = hits.AsArray().Count.Should().Be(2);
		_ = response.Get<JsonNode>("hits.total")!["relation"]!.GetValue<string>().Should().Be("eq");
		_ = response.Get<string>("hits.hits").Should().BeNull("an array is not a string: read it as a JsonNode");
		_ = response.Body!["hits"]!["hits"]![0]!["_source"]!["title"]!.GetValue<string>().Should().Be("hello");
	}
}

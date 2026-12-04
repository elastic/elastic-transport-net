// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using Elastic.Transport.Products.Elasticsearch;
using AwesomeAssertions;

namespace Elastic.Transport.Tests.Products.Elasticsearch;

public class IsExpectedResponseContentTypeTests
{
	[Test]
	// Exact match
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/vnd.elasticsearch+json;compatible-with=8")]
	// Response is more verbose (extra parameters)
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/vnd.elasticsearch+json;compatible-with=8;charset=utf-8")]
	// Vendor MIME with compat-with stripped from the response
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/vnd.elasticsearch+json")]
	// Bare form (the part after the +)
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/json")]
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/json;charset=utf-8")]
	// x-ndjson bare form
	[Arguments("application/vnd.elasticsearch+x-ndjson;compatible-with=8", "application/vnd.elasticsearch+x-ndjson")]
	[Arguments("application/vnd.elasticsearch+x-ndjson;compatible-with=8", "application/x-ndjson")]
	// Canonical mapbox bare form (the SearchMvt path)
	[Arguments("application/vnd.elasticsearch+vnd.mapbox-vector-tile;compatible-with=8", "application/vnd.mapbox-vector-tile")]
	[Arguments("application/vnd.elasticsearch+vnd.mapbox-vector-tile;compatible-with=8", "application/vnd.elasticsearch+vnd.mapbox-vector-tile")]
	// Multi-value Accept — any vendor entry's bare form is acceptable
	[Arguments("application/vnd.elasticsearch+json,application/vnd.elasticsearch+x-ndjson", "application/x-ndjson")]
	[Arguments("application/vnd.elasticsearch+json,application/vnd.elasticsearch+x-ndjson", "application/json")]
	// Case-insensitive
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "APPLICATION/JSON")]
	public void Accepts(string accept, string responseContentType) =>
		new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
			.IsExpectedResponseContentType(accept, responseContentType)
			.Should()
			.BeTrue();

	[Test]
	// Plain Accept — bare-form rule must NOT trigger; only exact / prefix matches.
	[Arguments("application/json", "text/plain")]
	[Arguments("text/event-stream", "application/json")]
	// Non-elasticsearch vendor MIME as Accept — bare-form rule must NOT trigger
	// (third-party vendor MIMEs aren't owned by this product).
	[Arguments("application/vnd.mapbox-vector-tile", "application/json")]
	[Arguments("application/vnd.mapbox-vector-tile;compatible-with=8", "application/json")]
	// Vendor Accept — completely different MIME on response
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "text/html")]
	[Arguments("application/vnd.elasticsearch+x-ndjson;compatible-with=8", "application/json")]
	// Empty / null response
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", null)]
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "")]
	public void Rejects(string accept, string? responseContentType) =>
		new ElasticsearchProductRegistration(typeof(ElasticsearchProductRegistration))
			.IsExpectedResponseContentType(accept, responseContentType)
			.Should()
			.BeFalse();
}

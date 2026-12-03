// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#nullable enable

using Elastic.Transport.Products;
using AwesomeAssertions;

namespace Elastic.Transport.Tests.Products;

public class DefaultProductRegistrationContentTypeTests
{
	[Test]
	[Arguments("application/json", "application/json")]
	[Arguments("application/json", "application/json;charset=utf-8")]
	[Arguments("application/json", "APPLICATION/JSON")]
	[Arguments("text/event-stream", "text/event-stream")]
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/vnd.elasticsearch+json;compatible-with=8")]
	public void ReturnsTrueForExactOrPrefixMatch(string accept, string responseContentType) =>
		DefaultProductRegistration.Default.IsExpectedResponseContentType(accept, responseContentType).Should().BeTrue();

	[Test]
	[Arguments("application/json", "text/plain")]
	[Arguments("application/json", "application/xml")]
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/json")]
	[Arguments("application/vnd.elasticsearch+json;compatible-with=8", "application/vnd.elasticsearch+json")]
	[Arguments("application/json", null)]
	[Arguments("application/json", "")]
	public void ReturnsFalseForMismatchOrEmpty(string accept, string? responseContentType) =>
		DefaultProductRegistration.Default.IsExpectedResponseContentType(accept, responseContentType).Should().BeFalse();
}

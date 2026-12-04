// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using AwesomeAssertions;
using Elastic.Transport.Products.Elasticsearch;

namespace Elastic.Transport.Tests;

public class TestableResponseFactoryTests
{
	/// <summary>
	/// Class used for testing purposes only
	/// </summary>
	private sealed class TestableResponse : ElasticsearchResponse
	{
	}

	[Test]
	public void CreateSuccessfulResponseShouldBeValid()
	{
		var response = TestableResponseFactory.CreateSuccessfulResponse<TestableResponse>(new(), 200);
		_ = response.IsValidResponse.Should().BeTrue();
	}

	[Test]
	public void CreateSuccessfulResponseApiCallDetailsShouldContainStatusCode()
	{
		var response = TestableResponseFactory.CreateSuccessfulResponse<TestableResponse>(new(), 200);
		_ = response.ApiCallDetails.HttpStatusCode.Should().Be(200);
	}

	[Test]
	public void CreateSuccessfulResponseApiCallDetailsShouldBeSuccessful()
	{
		var response = TestableResponseFactory.CreateSuccessfulResponse<TestableResponse>(new(), 200);
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	[Test]
	public void CreateResponseGivenBadResponseShouldNotBeValid()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.IsValidResponse.Should().BeFalse();
	}

	[Test]
	public void CreateResponseApiCallDetailsShouldContainStatusCode()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.ApiCallDetails.HttpStatusCode.Should().Be(400);
	}

	[Test]
	public void CreateResponseApiCallDetailsShouldNotBeSuccessful()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
	}

	[Test]
	public void CreateResponseResponseShouldIncludeDebugInfo()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.DebugInformation.Should().NotBeNull();
	}

	[Test]
	public void CreateResponseOriginalExceptionShouldBeNull()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.TryGetOriginalException(out var exception);
		_ = exception.Should().BeNull();
	}

	[Test]
	public void CreateResponseElasticsearchServerErrorShouldBeNull()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.ElasticsearchServerError.Should().BeNull();
	}

	[Test]
	public void CreateResponseElasticsearchWarningsShouldBeEmpty()
	{
		var response = TestableResponseFactory.CreateResponse<TestableResponse>(new(), 400, false);
		_ = response.ElasticsearchWarnings.Should().BeEmpty();
	}
}

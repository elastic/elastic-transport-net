// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using Elastic.Transport;
using AwesomeAssertions;
using static Elastic.Transport.HttpMethod;

namespace Elastic.Elasticsearch.IntegrationTests;

[ClassDataSource<SecurityCluster>(Shared = SharedType.PerClass)]
[NotInParallel]
public class SecurityClusterTests(SecurityCluster cluster) : IntegrationTestBase<SecurityCluster>(cluster)
{
	private static readonly EndpointPath Root = new(GET, "/");

	[Test]
	public async Task AsyncRequestDoesNotThrow()
	{
		var response = await RequestHandler.RequestAsync<StringResponse>(Root);
		_ = response.ApiCallDetails.Should().NotBeNull();
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	[Test]
	public void SyncRequestDoesNotThrow()
	{
		var response = RequestHandler.Request<StringResponse>(Root);
		_ = response.ApiCallDetails.Should().NotBeNull();
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue();
	}

	[Test]
	public void SyncRequestDoesNotThrowOnBadAuth()
	{
		var response = RequestHandler.Request<StringResponse>(Root, null,
			new RequestConfiguration
			{
				Authentication = new BasicAuthentication("unknown-user", "bad-password")
			}
		);
		_ = response.ApiCallDetails.Should().NotBeNull();
		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeFalse();
	}
}

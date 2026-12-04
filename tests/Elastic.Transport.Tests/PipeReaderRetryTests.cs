// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

// PostData.PipeReader exists on modern .NET only.
#if NET
using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests;

/// <summary>The pipeline writes a body again for every node it retries on; a PipeReader can only be read once.</summary>
public class PipeReaderRetryTests
{
	private static PostData Body() => PostData.PipeReader(PipeReader.Create(new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}"))));

	[Test]
	public async Task ABufferedBodyIsSentAgainFromItsBytes()
	{
		using var config = new TransportConfiguration();
		var body = Body();
		var first = new MemoryStream();
		var second = new MemoryStream();

		await body.WriteAsync(first, config, disableDirectStreaming: true, default);
		await body.WriteAsync(second, config, disableDirectStreaming: true, default);

		_ = Encoding.UTF8.GetString(first.ToArray()).Should().Be("{\"a\":1}");
		_ = second.ToArray().Should().Equal(first.ToArray());
	}

	[Test]
	public async Task AStreamedBodyThatWasSentSaysWhyItCannotBeSentAgain()
	{
		using var config = new TransportConfiguration();
		var body = Body();
		await body.WriteAsync(new MemoryStream(), config, disableDirectStreaming: false, default);

		var again = async () => await body.WriteAsync(new MemoryStream(), config, disableDirectStreaming: false, default);

		_ = (await again.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("DisableDirectStreaming");
	}
}
#endif

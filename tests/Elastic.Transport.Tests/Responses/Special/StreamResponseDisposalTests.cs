// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#if NETCOREAPP3_0_OR_GREATER
using System;
using System.IO;
using System.Threading.Tasks;
using AwesomeAssertions;

namespace Elastic.Transport.Tests.Responses.Special;

public class StreamResponseDisposalTests
{
	private sealed class TrackingStream : MemoryStream
	{
		public int Disposed { get; private set; }
		public int DisposedAsync { get; private set; }

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				Disposed++;
			base.Dispose(disposing);
		}

		public override ValueTask DisposeAsync()
		{
			DisposedAsync++;
			return base.DisposeAsync();
		}
	}

	[Test]
	public async Task AwaitUsingDisposesTheStreamAsynchronously()
	{
		var stream = new TrackingStream();

		await using (new StreamResponse(stream, "application/json"))
		{ }

		_ = stream.DisposedAsync.Should().Be(1);
	}

	[Test]
	public async Task DisposingTwiceDisposesTheStreamOnce()
	{
		var stream = new TrackingStream();
		var response = new StreamResponse(stream, "application/json");

		await response.DisposeAsync();
		await response.DisposeAsync();
		response.Dispose();

		// MemoryStream.DisposeAsync calls Dispose once itself: one release of the stream counts one of each
		_ = stream.DisposedAsync.Should().Be(1);
		_ = stream.Disposed.Should().Be(1);
	}

	[Test]
	public async Task DisposeAfterDisposeAsyncIsANoOp()
	{
		var stream = new TrackingStream();
		var response = new StreamResponse(stream, "application/json");

		await response.DisposeAsync();
		response.Dispose();

		_ = stream.Disposed.Should().Be(1, "MemoryStream.DisposeAsync calls Dispose once, and the second call must not add one");
	}

	[Test]
	public async Task SyncDisposeStillWorks()
	{
		var stream = new TrackingStream();
		var response = new StreamResponse(stream, "application/json");

		response.Dispose();
		await response.DisposeAsync();

		_ = stream.Disposed.Should().Be(1);
		_ = stream.DisposedAsync.Should().Be(0);
	}
}
#endif

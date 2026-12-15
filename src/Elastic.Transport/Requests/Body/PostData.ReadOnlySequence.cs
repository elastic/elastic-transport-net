// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

#if !NETSTANDARD2_0 && !NETFRAMEWORK
using System;
using System.Buffers;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Elastic.Transport;

public abstract partial class PostData
{
	/// <summary>
	/// Create a <see cref="PostData"/> instance that writes the segments of <paramref name="bytes"/> to the output <see cref="Stream"/>, in order,
	/// without joining them into one buffer first.
	/// <para>
	/// Unlike <c>PostData.PipeReader</c>, the sequence is not consumed: the body can be written again, so a request that is
	/// retried sends the same bytes. The memory the sequence points at must stay valid and unchanged until the request ended.
	/// </para>
	/// </summary>
	public static PostData ReadOnlySequence(ReadOnlySequence<byte> bytes) => new PostDataReadOnlySequence(bytes);

	private class PostDataReadOnlySequence : PostData
	{
		private readonly ReadOnlySequence<byte> _sequence;

		protected internal PostDataReadOnlySequence(ReadOnlySequence<byte> item)
		{
			_sequence = item;
			Type = PostType.ReadOnlySequence;
		}

		public override void Write(Stream writableStream, ITransportConfiguration settings, bool disableDirectStreaming)
		{
			if (_sequence.IsEmpty)
				return;

			MemoryStream? buffer = null;

			if (!disableDirectStreaming)
			{
				foreach (var segment in _sequence)
					writableStream.Write(segment.Span);
			}
			else
			{
				WrittenBytes ??= _sequence.ToArray();
				buffer = settings.MemoryStreamFactory.Create(WrittenBytes);
			}
			FinishStream(writableStream, buffer, disableDirectStreaming);
		}

		public override async Task WriteAsync(
			Stream writableStream,
			ITransportConfiguration settings,
			bool disableDirectStreaming,
			CancellationToken cancellationToken
		)
		{
			if (_sequence.IsEmpty)
				return;

			MemoryStream? buffer = null;

			if (!disableDirectStreaming)
			{
				foreach (var segment in _sequence)
					await writableStream.WriteAsync(segment, cancellationToken).ConfigureAwait(false);
			}
			else
			{
				WrittenBytes ??= _sequence.ToArray();
				buffer = settings.MemoryStreamFactory.Create(WrittenBytes);
			}

			await FinishStreamAsync(writableStream, buffer, disableDirectStreaming, cancellationToken).ConfigureAwait(false);
		}
	}
}
#endif

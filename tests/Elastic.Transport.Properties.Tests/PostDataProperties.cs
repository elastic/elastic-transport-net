// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.Buffers;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;

namespace Elastic.Transport.Properties.Tests;

/// <summary>
/// A request body is written by Write or by WriteAsync, with or without buffering for diagnostics, and for six kinds of body.
/// All of those must produce the same bytes, and the buffered copy must be the bytes that were sent.
/// </summary>
public class PostDataProperties
{
	private static readonly TransportConfiguration Settings = new(new Uri("http://localhost:9200"));

	private static readonly Gen<string> Text = Gen.Int[0x20, 0xD7FF].Select(i => (char)i).Array[0, 60].Select(c => new string(c));

	private sealed record Body(string Kind, PostData Data, byte[] Expected);

	private static readonly Gen<Body> Bodies = Gen.OneOf(
		Gen.Byte.Array[0, 400].Select(b => new Body("bytes", PostData.Bytes(b), b)),
		Gen.Byte.Array[0, 400].Select(b => new Body("read-only memory", PostData.ReadOnlyMemory(b), b)),
		Gen.Select(Gen.Byte.Array[0, 400], Gen.Int[0, 400].Array[0, 6]).Select((b, cuts) => new Body("read-only sequence", PostData.ReadOnlySequence(Segmented(b, cuts)), b)),
		Text.Select(t => new Body("string", PostData.String(t), Encoding.UTF8.GetBytes(t))),
		Text.Select(t =>
		{
			var node = new JsonObject { ["v"] = t };
			return new Body("serializable", PostData.Serializable(node), Encoding.UTF8.GetBytes(node.ToJsonString()));
		}),
		Text.Array[0, 5].Select(lines => new Body("multi json", PostData.MultiJson(lines), Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")))))
	);

	private static readonly bool[] BufferModes = [false, true];

	private static byte[] Sync(PostData data, bool buffer)
	{
		using var stream = new MemoryStream();
		data.Write(stream, Settings, buffer);
		return stream.ToArray();
	}

	private static byte[] Async(PostData data, bool buffer)
	{
		using var stream = new MemoryStream();
		data.WriteAsync(stream, Settings, buffer, CancellationToken.None).GetAwaiter().GetResult();
		return stream.ToArray();
	}

	[Test]
	public void EveryBodyWritesTheSameBytesSyncOrAsyncBufferedOrNot() =>
		Bodies.Sample(
			body =>
			{
				foreach (var buffer in BufferModes)
				{
					_ = Sync(body.Data, buffer).Should().Equal(body.Expected, $"{body.Kind}, sync, buffered={buffer}");
					_ = Async(body.Data, buffer).Should().Equal(body.Expected, $"{body.Kind}, async, buffered={buffer}");
				}
			},
			iter: 600
		);

	[Test]
	public void WhenBufferedTheBytesKeptForDiagnosticsAreTheBytesThatWereSent() =>
		Bodies.Sample(
			body =>
			{
				var sent = Sync(body.Data, buffer: true);

				// An empty body leaves WrittenBytes null (nothing was written), which reads the same as empty.
				_ = (body.Data.WrittenBytes ?? []).Should().Equal(sent, body.Kind);
			},
			iter: 400
		);

	[Test]
	public void ABodyCanBeWrittenAgainAndGivesTheSameBytes() =>
		Bodies.Sample(
			body =>
			{
				var first = Sync(body.Data, buffer: false);
				var second = Sync(body.Data, buffer: false);

				_ = second.Should().Equal(first, $"{body.Kind}: a retry sends the same body");
			},
			iter: 300
		);

	/// <summary>The bytes as a sequence cut at <paramref name="cuts"/> (clamped, in any order, repeats make empty segments).</summary>
	internal static ReadOnlySequence<byte> Segmented(byte[] bytes, int[] cuts)
	{
		var points = cuts.Select(c => Math.Min(c, bytes.Length)).Append(0).Append(bytes.Length).OrderBy(c => c).ToArray();
		Segment? first = null;
		Segment? last = null;
		for (var i = 0; i < points.Length - 1; i++)
		{
			var next = new Segment(bytes.AsMemory(points[i], points[i + 1] - points[i]));
			if (last is null)
				first = next;
			else
				last.Append(next);
			last = next;
		}
		return first is null || last is null ? ReadOnlySequence<byte>.Empty : new ReadOnlySequence<byte>(first, 0, last, last.Memory.Length);
	}

	private sealed class Segment : ReadOnlySequenceSegment<byte>
	{
		public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

		public void Append(Segment next)
		{
			next.RunningIndex = RunningIndex + Memory.Length;
			Next = next;
		}
	}

	/// <summary>Counts the calls, to see that a sequence is written segment by segment and not joined first. Not a MemoryStream: that one calls its own overloads.</summary>
	private sealed class CountingStream : Stream
	{
		private readonly MemoryStream _inner = new();

		public int Writes { get; private set; }

		public byte[] ToArray() => _inner.ToArray();

		public override void Write(byte[] buffer, int offset, int count)
		{
			Writes++;
			_inner.Write(buffer, offset, count);
		}

		public override void Write(ReadOnlySpan<byte> buffer)
		{
			Writes++;
			_inner.Write(buffer);
		}

		public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
		{
			Writes++;
			_inner.Write(buffer.Span);
			return ValueTask.CompletedTask;
		}

		public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
		{
			Writes++;
			_inner.Write(buffer, offset, count);
			return Task.CompletedTask;
		}

		public override void Flush() { }

		public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

		public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

		public override void SetLength(long value) => throw new NotSupportedException();

		public override bool CanRead => false;

		public override bool CanSeek => false;

		public override bool CanWrite => true;

		public override long Length => _inner.Length;

		public override long Position
		{
			get => _inner.Position;
			set => throw new NotSupportedException();
		}

		protected override void Dispose(bool disposing)
		{
			if (disposing)
				_inner.Dispose();
			base.Dispose(disposing);
		}
	}

	private static readonly Gen<(byte[] Bytes, int[] Cuts)> Splits = Gen.Select(Gen.Byte.Array[0, 600], Gen.Int[0, 600].Array[0, 12]).Select((b, c) => (b, c));

	[Test]
	public void ASequenceIsTheSameBytesWhereverItIsCut() =>
		Splits.Sample(
			split =>
			{
				var data = PostData.ReadOnlySequence(Segmented(split.Bytes, split.Cuts));
				foreach (var buffer in BufferModes)
				{
					_ = Sync(data, buffer).Should().Equal(split.Bytes, $"sync, buffered={buffer}");
					_ = Async(data, buffer).Should().Equal(split.Bytes, $"async, buffered={buffer}");
				}
			},
			iter: 800
		);

	[Test]
	public void ASequenceIsWrittenOneSegmentAtATimeAndNeverJoined() =>
		Splits.Sample(
			split =>
			{
				var sequence = Segmented(split.Bytes, split.Cuts);
				var data = PostData.ReadOnlySequence(sequence);

				using var sync = new CountingStream();
				data.Write(sync, Settings, disableDirectStreaming: false);
				using var async = new CountingStream();
				data.WriteAsync(async, Settings, disableDirectStreaming: false, CancellationToken.None).GetAwaiter().GetResult();

				_ = sync.ToArray().Should().Equal(split.Bytes);
				_ = async.ToArray().Should().Equal(split.Bytes);
				// an empty sequence writes nothing at all, any other one a write for each of its segments as they are
				_ = sync.Writes.Should().Be(sequence.IsEmpty ? 0 : CountSegments(sequence), "one write per segment");
				_ = async.Writes.Should().Be(sync.Writes, "sync and async write the same pieces");
			},
			iter: 400
		);

	private static int CountSegments(ReadOnlySequence<byte> sequence)
	{
		var n = 0;
		foreach (var _ in sequence)
			n++;
		return n;
	}

	[Test]
	public void ASequenceIsNotConsumedSoARetrySendsTheSameBytes() =>
		Splits.Sample(
			split =>
			{
				var data = PostData.ReadOnlySequence(Segmented(split.Bytes, split.Cuts));
				for (var attempt = 0; attempt < 3; attempt++)
					_ = Sync(data, buffer: attempt % 2 == 0).Should().Equal(split.Bytes, $"attempt {attempt}");
			},
			iter: 300
		);

	[Test]
	public void ASequenceReportsItsKind() =>
		Splits.Sample(split => PostData.ReadOnlySequence(Segmented(split.Bytes, split.Cuts)).Type.Should().Be(PostType.ReadOnlySequence), iter: 50);
}

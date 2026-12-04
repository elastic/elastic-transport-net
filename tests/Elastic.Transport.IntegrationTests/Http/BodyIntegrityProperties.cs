// Licensed to Elasticsearch B.V under one or more agreements.
// Elasticsearch B.V licenses this file to you under the Apache 2.0 License.
// See the LICENSE file in the project root for more information

using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AwesomeAssertions;
using CsCheck;
using Elastic.Transport.IntegrationTests.Plumbing;
using Microsoft.AspNetCore.Mvc;

namespace Elastic.Transport.IntegrationTests.Http;

/// <summary>Says what it was sent: how long the body was and its hash once decoded, and how it travelled.</summary>
[ApiController, Route("[controller]")]
public class RawBodyController : ControllerBase
{
	[HttpPost]
	public async Task<IActionResult> Post()
	{
		await using var buffer = new MemoryStream();
		await Request.Body.CopyToAsync(buffer);
		var raw = buffer.ToArray();
		var encoding = Request.Headers.ContentEncoding.ToString();
		var decoded = raw;
		if (encoding.Contains("gzip", StringComparison.Ordinal))
		{
			using var gunzip = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
			using var plain = new MemoryStream();
			await gunzip.CopyToAsync(plain);
			decoded = plain.ToArray();
		}

		return new JsonResult(
			new
			{
				length = decoded.Length,
				sha256 = Convert.ToHexString(SHA256.HashData(decoded)),
				encoding,
				chunked = Request.Headers.TransferEncoding.ToString().Contains("chunked", StringComparison.OrdinalIgnoreCase),
				contentLength = Request.ContentLength
			}
		);
	}
}

/// <summary>A body arrives as it was sent, whatever its size (the sizes buffers break at above all), how it was made, how it was written, compressed or not.</summary>
[ClassDataSource<TestServerFixture>(Shared = SharedType.PerAssembly)]
public class BodyIntegrityProperties(TestServerFixture instance) : AssemblyServerTestsBase(instance)
{
	public sealed record BodyCase(string Kind, byte[] Expected, PostData Data, bool Compress, bool Chunked, bool NoDirectStreaming)
	{
		public override string ToString() => $"{Kind} {Expected.Length} bytes compress={Compress} chunked={Chunked} noDirectStreaming={NoDirectStreaming}";
	}

	// the lengths where buffers, pages and chunks end, and one either side of each
	private static readonly int[] Edges = [0, 1, 2, 4095, 4096, 4097, 8191, 8192, 8193, 16383, 16384, 16385, 65535, 65536, 65537, 81919, 81920, 81921, 1048575, 1048576, 1048577];

	private static readonly Gen<int> Length = Gen.Frequency((3, Gen.OneOf(Edges.Select(e => Gen.Const(e)).ToArray())), (2, Gen.Int[0, 200]), (1, Gen.Int[0, 300_000]));

	private static Gen<BodyCase> Cases(bool bigAllowed) =>
		from length in bigAllowed ? Length : Gen.Int[0, 70_000]
		from kind in Gen.Int[0, 4]
		from compress in Gen.Bool
		from chunked in Gen.Bool
		from noDirect in Gen.Bool
		from seed in Gen.Byte.Array[1, 1]
		from step in Gen.Int[1, 9000]
		select Make(length, kind, compress, chunked, noDirect, seed[0], step);

	private static BodyCase Make(int length, int kind, bool compress, bool chunked, bool noDirect, byte seed, int step)
	{
		var bytes = new byte[length];
		for (var i = 0; i < length; i++)
			bytes[i] = (byte)(seed + i * 31 + i / 251);

		switch (kind)
		{
			case 0:
				return new BodyCase("Bytes", bytes, PostData.Bytes(bytes), compress, chunked, noDirect);
			case 1:
				return new BodyCase("ReadOnlyMemory", bytes, PostData.ReadOnlyMemory(bytes), compress, chunked, noDirect);
			case 2:
				// text, with characters of one to four bytes
				var text = string.Concat(Enumerable.Range(0, length / 3).Select(i => (i % 7) switch { 0 => "é", 1 => "€", 2 => "😀", _ => "a" }));
				return new BodyCase("String", Encoding.UTF8.GetBytes(text), PostData.String(text), compress, chunked, noDirect);
			case 3:
				// written in pieces that do not line up with any buffer
				return new BodyCase(
					"StreamHandler",
					bytes,
					PostData.StreamHandler(
						bytes,
						(b, stream) =>
						{
							for (var o = 0; o < b.Length; o += step)
								stream.Write(b, o, Math.Min(step, b.Length - o));
						},
						async (b, stream, ct) =>
						{
							for (var o = 0; o < b.Length; o += step)
								await stream.WriteAsync(b.AsMemory(o, Math.Min(step, b.Length - o)), ct);
						}
					),
					compress,
					chunked,
					noDirect
				);
			default:
				var lines = Enumerable.Range(0, Math.Max(1, length / 40)).Select(i => $"{{\"i\":{i}}}").ToList();
				return new BodyCase("MultiJson", Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n"))), PostData.MultiJson(lines), compress, chunked, noDirect);
		}
	}

	private async Task<(int Length, string Sha, string Encoding, bool Chunked, long? ContentLength)> SendAsync(BodyCase c, bool isAsync)
	{
		var config = new TransportConfiguration(new SingleNodePool(Server.Uri))
		{
			EnableHttpCompression = c.Compress,
			TransferEncodingChunked = c.Chunked,
			DisableDirectStreaming = c.NoDirectStreaming
		};
		var transport = new DistributedTransport(config);

		var response = isAsync
			? await transport.PostAsync<StringResponse>("/rawbody", c.Data, CancellationToken.None)
			: transport.Post<StringResponse>("/rawbody", c.Data);

		_ = response.ApiCallDetails.HasSuccessfulStatusCode.Should().BeTrue($"{c}: {response.ApiCallDetails.DebugInformation}");
		using var json = JsonDocument.Parse(response.Body);
		var root = json.RootElement;
		return (
			root.GetProperty("length").GetInt32(),
			root.GetProperty("sha256").GetString()!,
			root.GetProperty("encoding").GetString()!,
			root.GetProperty("chunked").GetBoolean(),
			root.GetProperty("contentLength").ValueKind == JsonValueKind.Null ? null : root.GetProperty("contentLength").GetInt64()
		);
	}

	private async Task Arrives(BodyCase c, bool isAsync)
	{
		var seen = await SendAsync(c, isAsync);
		var because = $"{c} ({(isAsync ? "async" : "sync")}), the server saw {seen}";
		_ = seen.Length.Should().Be(c.Expected.Length, because);
		_ = seen.Sha.Should().Be(Convert.ToHexString(SHA256.HashData(c.Expected)), because);
		_ = (seen.Encoding.Contains("gzip", StringComparison.Ordinal)).Should().Be(c.Compress, $"compressed only when asked: {because}");
	}

	[Test]
	public async Task ABodyArrivesAsItWasSentAsync()
	{
		await Cases(bigAllowed: true).SampleAsync(c => Arrives(c, isAsync: true), iter: 80, threads: 4);
	}

	[Test]
	public async Task ABodyArrivesAsItWasSentSync()
	{
		await Cases(bigAllowed: false).SampleAsync(c => Arrives(c, isAsync: false), iter: 60, threads: 4);
	}

	// A property finds this only one run in four, so it is pinned: an empty string body writes nothing,
	// which left DisableDirectStreaming with no bytes to replay and ByteArrayContent(null) threw.
	[Test]
	[Arguments(false, false, true)]
	[Arguments(true, false, true)]
	[Arguments(false, true, true)]
	[Arguments(false, false, false)]
	public async Task AnEmptyStringBodyArrivesEmpty(bool compress, bool chunked, bool noDirect)
	{
		foreach (var isAsync in new[] { true, false })
			await Arrives(new BodyCase("String", [], PostData.String(""), compress, chunked, noDirect), isAsync);
	}
}

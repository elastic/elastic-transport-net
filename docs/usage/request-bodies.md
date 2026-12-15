---
navigation_title: Request bodies
---

# Request bodies

A request body is a `PostData`. You create one with a static factory, and the transport writes it to the HTTP request. The factories differ in who serializes the data and in how much memory the transport uses.

## Choose a body

| You have | Use | Serialized by |
|---|---|---|
| A JSON string | `PostData.String` or the string itself | you |
| A `byte[]` | `PostData.Bytes` or the array itself | you |
| A `ReadOnlyMemory<byte>` | `PostData.ReadOnlyMemory` | you |
| A `ReadOnlySequence<byte>`, in several segments | `PostData.ReadOnlySequence` | you |
| An object | `PostData.Serializable<T>` | the transport's [serializer](serialization.md) |
| Many objects for a bulk call | `PostData.MultiJson` | the transport's serializer |
| Full control over the stream | `PostData.StreamHandler<T>` | your callback |
| A `PipeReader` to forward (.NET 10) | `PostData.PipeReader` | already bytes |
| An object, written straight to a pipe (.NET 10) | `PostData.PipeWriter<T>` | your callback |

A string and a byte array convert to `PostData` implicitly, so a call can take them directly.

```csharp
var response = await transport.PostAsync<StringResponse>("/my-index/_doc", """{ "title": "Hello" }""");
```

## Text and bytes

`PostData.String`, `PostData.Bytes` and `PostData.ReadOnlyMemory` send what you give them. Use them when you already have the JSON, for example from a template or from another service. The transport does not parse the data.

```csharp
byte[] json = "{ \"title\": \"Hello\" }"u8.ToArray();
await transport.PostAsync<StringResponse>("/my-index/_doc", PostData.Bytes(json));
```

## Segments

`PostData.ReadOnlySequence` writes the segments of a `ReadOnlySequence<byte>` to the request one after the other, so a body that lives in several buffers (a memory mapped file, a pooled buffer list, the result of a `PipeReader.ReadAsync`) is sent without being joined into one array first. The sequence is not consumed, unlike `PostData.PipeReader`, so a request that the transport retries sends the same bytes again. The memory must stay valid and unchanged until the request has ended.

```csharp
await transport.PostAsync<StringResponse>("/_bulk", PostData.ReadOnlySequence(sequence));
```

## Objects

`PostData.Serializable<T>` serializes an object with the configured `Serializer`. With the default System.Text.Json serializer, pass the `JsonTypeInfo<T>` from a source-generated context so that the call works with trimming and native AOT.

```csharp
public record Document(string Title);

[JsonSerializable(typeof(Document))]
internal partial class AppJsonContext : JsonSerializerContext;

var body = PostData.Serializable(new Document("Hello"), AppJsonContext.Default.Document);
await transport.PostAsync<StringResponse>("/my-index/_doc", body);
```

See [serialization](serialization.md) for the serializer and for AOT.

## Bulk bodies: newline-delimited JSON

The bulk and multi-search APIs take one JSON document per line. `PostData.MultiJson` writes each item, then a newline, and sends the lines as they are written. It does not build the whole body in memory first.

```csharp
var lines = new[]
{
    """{ "index": { "_index": "my-index" } }""",
    """{ "title": "first" }""",
    """{ "index": { "_index": "my-index" } }""",
    """{ "title": "second" }""",
};

var response = await transport.PostAsync<StringResponse>("/_bulk", PostData.MultiJson(lines));
```

Pass objects instead of strings, and the transport serializes each one: `PostData.MultiJson(items, typeInfo)`.

## Write to the stream yourself

`PostData.StreamHandler<T>` hands you the request stream. Use it when the body comes from a source that you read in pieces, such as a file or a database cursor. You pass the state that the callbacks need, so the callbacks capture nothing.

```csharp
var path = "documents.json";

var body = PostData.StreamHandler(
    path,
    (file, stream) =>
    {
        using var source = File.OpenRead(file);
        source.CopyTo(stream);
    },
    async (file, stream, cancellationToken) =>
    {
        await using var source = File.OpenRead(file);
        await source.CopyToAsync(stream, cancellationToken);
    }
);

await transport.PostAsync<StringResponse>("/my-index/_bulk", body);
```

Supply both callbacks, because the transport calls the synchronous one for `Post` and the asynchronous one for `PostAsync`. The callbacks run again for each attempt on a new node, so write them so that they can run more than once.

## Pipes (.NET 10 and later)

`PostData.PipeReader` forwards an existing `PipeReader` as the body. `PostData.PipeWriter<T>` gives you a `PipeWriter` to serialize into. Neither allocates an intermediate buffer. [Zero-copy pipes](pipe-streaming.md) has the details and a proxy example.

```csharp
var body = PostData.PipeWriter(new Document("Hello"), async (document, writer, cancellationToken) =>
{
    await JsonSerializer.SerializeAsync(writer, document, AppJsonContext.Default.Document, cancellationToken);
});
```

::::{important}
A `PipeReader` can be read once. When a request fails over to another node, the transport must send the body again. For a streamed `PipeReader` it cannot, and the retry reports why instead of sending a partial body. Turn on `DisableDirectStreaming` for such a request to let the transport buffer the body, so that it can be sent again.
::::

## Compression

`EnableHttpCompression` is on by default. The transport compresses request bodies with gzip, sets `Content-Encoding: gzip`, and accepts compressed responses. Turn it off for a transport or for one request when the server does not accept compressed requests or when the bodies are too small to benefit.

```csharp
var settings = new TransportConfigurationDescriptor(pool).EnableHttpCompression(false);
```

## Keep the bytes for debugging

By default the transport streams the body and does not keep it. `DisableDirectStreaming` makes the transport buffer the request and response bytes, and then `ApiCallDetails.RequestBodyInBytes` and `ResponseBodyInBytes` hold them. The buffering costs memory, so use it for debugging and for requests that must be retried.

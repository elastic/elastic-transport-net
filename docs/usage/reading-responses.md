---
navigation_title: Reading responses
---

# Reading responses

The response type decides when the body is read. This page covers the ways to read it: whole, as a stream, as a pipe, and into a type of your own.

## Whole bodies

`StringResponse`, `BytesResponse` and `JsonResponse` read the body before they return. They are the right choice for small payloads. The response is a plain object, and there is nothing to dispose.

## Stream a body

With `StreamResponse`, the body is an open `Stream` on the HTTP connection. Read it once, from start to end, and dispose the response when you finish (`await using`, or `using` where `IAsyncDisposable` is not available). Disposal releases the connection to the pool.

### Copy to a file or another stream

```csharp
await using var response = await transport.GetAsync<StreamResponse>("/my-index/_search");

await using var file = File.Create("results.json");
await response.Body.CopyToAsync(file);
```

### Read line by line

An NDJSON response, such as a scroll export, holds one JSON document per line. A `StreamReader` over the body reads one line at a time, and only that line is in memory.

```csharp
await using var response = await transport.GetAsync<StreamResponse>("/exports/orders");
using var reader = new StreamReader(response.Body);

while (await reader.ReadLineAsync() is { } line)
    Console.WriteLine(line);
```

### Deserialize while you read

`JsonSerializer` reads from a stream, so you can turn the body into objects without a string in between.

```csharp
await using var response = await transport.GetAsync<StreamResponse>("/my-index/_doc/1");

if (response.ApiCallDetails.HasSuccessfulStatusCode)
{
    var document = await JsonSerializer.DeserializeAsync(response.Body, AppJsonContext.Default.Document);
}
```

For an array, `JsonSerializer.DeserializeAsyncEnumerable` gives you each element as it arrives.

### Write to a response stream

To forward an answer to a caller, copy the body into the caller's output stream. In ASP.NET Core, that stream is `HttpResponse.Body`.

```csharp
app.MapGet("/search/{index}", async (string index, HttpContext context, ITransport transport) =>
{
    await using var response = await transport.GetAsync<StreamResponse>($"/{index}/_search", context.RequestAborted);

    context.Response.StatusCode = response.ApiCallDetails.HttpStatusCode ?? 502;
    context.Response.ContentType = response.ContentType;
    await response.Body.CopyToAsync(context.Response.Body, context.RequestAborted);
});
```

## Read from a pipe (.NET 10 and later)

`PipeResponse` gives you a `PipeReader` over the body, and `CopyToAsync` forwards it to a `PipeWriter` without an intermediate buffer. Use pipes when you proxy or deserialize large bodies and care about backpressure. [Zero-copy pipes](pipe-streaming.md) has the examples.

## When the response is an error

A streamed response can be an error page or a JSON error. Check `ApiCallDetails.HasSuccessfulStatusCode` before you deserialize, because the body of a `500` is not the body of a `200`. For a failed status the transport also keeps the bytes in `ApiCallDetails.ResponseBodyInBytes`, so you can read the message there.

A `200` whose content type does not match the request's `Accept` value throws a `TransportException` for `StreamResponse` and `PipeResponse`, because the body would be empty. Set `Accept` on the request, or to `*/*`, to accept any content type.

## Build a typed response

A typed response needs two things: a class that holds the result, and a builder that creates it from the stream.

Skip the builder when the configured serializer can already read the class. The transport's default builder accepts any `TransportResponse` and deserializes it with the serializer, so a plain class with a parameterless constructor and `[JsonPropertyName]` properties works as it is. Clients with many endpoints use this, with one converter or `JsonTypeInfo` for each response. Write a builder when the format is not what the serializer reads, or when the response needs the stream, the content type or the status code to decide what to build. See [scale to many endpoints](../build-a-client/typed-endpoints.md#scale-to-many-endpoints).

::::{stepper}

:::{step} Define the response

Derive from `TransportResponse<T>`. The class needs a public parameterless constructor. `Body` has a protected setter, so give the class a constructor that sets it.

```csharp
public sealed class DocumentResponse : TransportResponse<Document>
{
    public DocumentResponse() { }

    public DocumentResponse(Document body) => Body = body;

    public bool Found => Body is not null;
}
```
:::

:::{step} Write the builder

Derive from `TypedResponseBuilder<TResponse>`. The transport gives you the stream, the content type and the content length. Implement the sync and async forms.

```csharp
public sealed class DocumentResponseBuilder : TypedResponseBuilder<DocumentResponse>
{
    protected override DocumentResponse Build(
        ApiCallDetails apiCallDetails, BoundConfiguration boundConfiguration,
        Stream responseStream, string contentType, long contentLength)
    {
        var serializer = boundConfiguration.ConnectionSettings.RequestResponseSerializer;
        return new DocumentResponse(serializer.Deserialize<Document>(responseStream));
    }

    protected override async ValueTask<DocumentResponse> BuildAsync(
        ApiCallDetails apiCallDetails, BoundConfiguration boundConfiguration,
        Stream responseStream, string contentType, long contentLength,
        CancellationToken cancellationToken = default)
    {
        var serializer = boundConfiguration.ConnectionSettings.RequestResponseSerializer;
        return new DocumentResponse(await serializer.DeserializeAsync<Document>(responseStream, cancellationToken));
    }
}
```
:::

:::{step} Register the builder

Register it where it should apply: on a request, on the transport configuration, or on the product registration for every client that uses it.

```csharp
// one request
var response = await transport.RequestAsync<DocumentResponse>(
    HttpMethod.GET, "/my-index/_doc/1", postData: null,
    localConfiguration: new RequestConfiguration { ResponseBuilders = [new DocumentResponseBuilder()] });

// every request on this transport
var settings = new TransportConfigurationDescriptor(pool).ResponseBuilder(new DocumentResponseBuilder());
```

The transport asks the builders in this order: the request's, the transport's, and the product's. The first one that can build the requested type wins.
:::

::::

The transport calls the builder when the response may have a body and its content type matches the request's `Accept` value. It calls the builder for error statuses too, so a `404` with a JSON body reaches your builder. Check `apiCallDetails.HasSuccessfulStatusCode` in the builder when an error body has a different shape.

::::{note}
Your builder owns the stream while it runs. Do not keep a reference to the stream after the builder returns, because the transport releases it.
::::

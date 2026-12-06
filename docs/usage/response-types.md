---
navigation_title: Response types
---

# Response types

The type argument of a call decides what you get back and what it costs. `transport.GetAsync<StringResponse>("/")` reads the body into a string. `transport.GetAsync<StreamResponse>("/")` gives you the stream and reads nothing.

Every response type carries `ApiCallDetails` (status code, nodes tried, audit trail, timings). Most also carry the body in `Body`.

## Choose a response type

| You want | Use | `Body` | Reads the body |
|---|---|---|---|
| To look into JSON without a class | [`JsonResponse`](json-response.md) | `JsonNode` | all, into a DOM |
| To print or log the answer | `StringResponse` | `string` | all |
| Raw bytes of a small payload | `BytesResponse` | `byte[]` | all |
| To stream a large payload | `StreamResponse` | `Stream` | none, you read it |
| To stream with pipes (.NET 10) | `PipeResponse` | `PipeReader` | none, you read it |
| Only the status | `VoidResponse` | none | none |
| JSON plus Elasticsearch errors | `ElasticsearchJsonResponse` | `JsonNode` | all, into a DOM |
| Your own type | [your `TransportResponse<T>`](reading-responses.md#build-a-typed-response) | `T` | all, by your builder |

All of these work with trimming and native AOT. The repository's `PublishAot` example (`examples/transport-aot-example`) publishes without warnings.

::::{important}
`StreamResponse` and `PipeResponse` hold a connection open until you dispose them. Always use `await using` (or `using` on .NET Framework and `netstandard2.0`, where `IAsyncDisposable` does not exist).
::::

## StringResponse and BytesResponse

These types read the whole body. `StringResponse` suits text and debugging, and `BytesResponse` suits small binary payloads. Neither parses the content, so neither fails on content that is not JSON.

When a call fails, the transport keeps the bytes that the server sent in `ApiCallDetails.ResponseBodyInBytes`, whatever the content type. An error page from a proxy is readable that way.

```csharp
var response = await transport.GetAsync<StringResponse>("/_cat/indices?v");
Console.WriteLine(response.Body);
```

## VoidResponse

`VoidResponse` is for a call whose result is its status, such as `HEAD`. The transport does not read the body, so it allocates nothing for it.

```csharp
var exists = (await transport.HeadAsync("/my-index")).ApiCallDetails.HasSuccessfulStatusCode;
```

## JsonResponse and ElasticsearchJsonResponse

`JsonResponse` parses the body into a `JsonNode` and reads values by a path. [Its own page](json-response.md) describes the path syntax and the type conversions.

`ElasticsearchJsonResponse` is a `JsonResponse` that also understands Elasticsearch. A failed request has its error parsed into `ElasticsearchServerError`, `IsValidResponse` says whether the request succeeded, and `ElasticsearchWarnings` holds the server warnings.

```csharp
var response = await transport.GetAsync<ElasticsearchJsonResponse>("/_cluster/health");

if (!response.IsValidResponse)
    Console.WriteLine(response.ElasticsearchServerError);

Console.WriteLine(response.Get<string>("status"));
```

## StreamResponse and PipeResponse

These types give you the body as it arrives. A large payload goes from the socket to wherever you send it, and the transport never holds it whole in memory. [Reading responses](reading-responses.md) shows the access patterns, and [zero-copy pipes](pipe-streaming.md) covers `PipeResponse`.

```csharp
await using var response = await transport.GetAsync<StreamResponse>("/my-index/_search");
await response.Body.CopyToAsync(destination);
```

## Your own response type

A typed response is a class that derives from `TransportResponse<T>`, plus an `IResponseBuilder` that fills it from the stream. [Build a typed response](reading-responses.md#build-a-typed-response) walks through both.

## What every response has

Whatever the type, `response.ApiCallDetails` says what happened:

| Member | Meaning |
|---|---|
| `HttpStatusCode` | The status code, or `null` when no node answered |
| `HasSuccessfulStatusCode` | `true` for a status the product counts as success |
| `IsCancelled` | The caller cancelled the request |
| `OriginalException` | The exception behind a failure, when there was one |
| `AuditTrail` | One entry for each node asked and each answer |
| `DebugInformation` | The audit trail and the request as text |
| `RequestBodyInBytes`, `ResponseBodyInBytes` | The bytes, when `DisableDirectStreaming` is on or the call failed |

See [diagnostics](diagnostics.md) for how to use them.

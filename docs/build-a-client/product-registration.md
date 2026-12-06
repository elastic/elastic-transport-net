---
navigation_title: A product registration
---

# A product registration

A `ProductRegistration` is the transport's only product-specific input. The transport calls it at the points where it needs a product decision. This page builds one for a service called Acme, member by member.

## What the transport asks

| The transport asks | Member | Why |
|---|---|---|
| What is this product called? | `Name`, `ServiceIdentifier`, `ProductAssemblyVersion` | The user agent, the meta header and traces |
| Which content type do I send and accept? | `DefaultContentType`, `TransformContentType`, `IsJsonContentType`, `IsExpectedResponseContentType` | The `Content-Type` and `Accept` headers, and whether a response is the kind that you asked for |
| Which status codes are a success? | `HttpStatusCodeClassifier` | `HasSuccessfulStatusCode`, and what counts as a bad response |
| Is a response valid? | `IsValidResponse` | The last word, for cases such as a `404` that is a normal answer |
| Can I ping a node, and how? | `SupportsPing`, `CreatePingEndpoint`, `Ping`, `PingAsync` | Checking a node that was dead |
| Can I sniff, and how? | `SupportsSniff`, `CreateSniffEndpoint`, `Sniff`, `SniffAsync`, `SniffOrder` | Learning the nodes from the cluster |
| Which nodes may take my requests? | `NodePredicate` | Leaving out nodes that cannot serve them |
| What does a failure say? | `IsErrorContentType`, `TryExtractError`, `TryGetServerErrorReason` | Parsing the error of a failed response |
| Which response headers do I read? | `ResponseHeadersToParse`, `DefaultHeadersToParse` | Headers that you want in `ApiCallDetails` |
| What do I add to traces and headers? | `MetaHeaderProvider`, `DefaultOpenTelemetryAttributes`, `ParseOpenTelemetryAttributesFromApiCallDetails` | Identifying your client |
| Which response builders do I add? | `ResponseBuilders` | Response types that only your product has |

The class has defaults for many of these, so you override only what differs.

## Build it step by step

::::{stepper}

:::{step} Name the product

Three abstract members identify the product. `ServiceIdentifier` is a short code that appears in the meta header.

```csharp
public sealed class AcmeProductRegistration : ProductRegistration
{
    public override string Name => "acme-client";
    public override string? ServiceIdentifier => "ac";
    public override string ProductAssemblyVersion { get; } =
        typeof(AcmeProductRegistration).Assembly.GetName().Version?.ToString() ?? "0.0.0";
```
:::

:::{step} Say what it sends and accepts

`DefaultContentType` becomes the `Accept` and `Content-Type` of requests that do not set their own. Return `null` to send none.

```csharp
    public override string? DefaultContentType => "application/json";
```
:::

:::{step} Classify status codes

`HttpStatusCodeClassifier` decides which status codes are a success. The transport uses it for `HasSuccessfulStatusCode`. A `404` is not a success here, but it still is an answer, and the transport returns it to your code and does not try another node.

```csharp
    public override bool HttpStatusCodeClassifier(HttpMethod method, int statusCode) =>
        statusCode is >= 200 and < 300;
```
:::

:::{step} Ping nodes

A ping checks a node that was dead before the transport sends real traffic to it. Set `SupportsPing`, build the endpoint, and send it through the invoker. The transport sets the timeout from `PingTimeout`.

```csharp
    public override bool SupportsPing => true;

    public override Endpoint CreatePingEndpoint(Node node, IRequestConfiguration requestConfiguration) =>
        new(new EndpointPath(HttpMethod.HEAD, "/health"), node);

    public override TransportResponse Ping(IRequestInvoker requestInvoker, Endpoint endpoint, BoundConfiguration boundConfiguration) =>
        requestInvoker.Request<VoidResponse>(endpoint, boundConfiguration, null);

    public override async Task<TransportResponse> PingAsync(
        IRequestInvoker requestInvoker, Endpoint endpoint, BoundConfiguration boundConfiguration, CancellationToken cancellationToken) =>
        await requestInvoker.RequestAsync<VoidResponse>(endpoint, boundConfiguration, null, cancellationToken).ConfigureAwait(false);
```

When `SupportsPing` is `false`, leave the ping members alone. The base class throws a clear `NotSupportedException` if something calls them.
:::

:::{step} Choose the nodes

`NodePredicate` filters the nodes that receive your requests. Return `true` for every node unless some nodes cannot serve requests.

```csharp
    public override bool NodePredicate(Node node) => true;
```
:::

:::{step} Fill in the rest

The remaining abstract members describe headers, traces and errors. A product that needs none of them returns empty values.

```csharp
    public override HeadersList ResponseHeadersToParse { get; } = new();
    public override IReadOnlyCollection<string> DefaultHeadersToParse() => [];
    public override MetaHeaderProvider MetaHeaderProvider { get; } =
        new DefaultMetaHeaderProvider(typeof(AcmeProductRegistration), "ac");
    public override IReadOnlyDictionary<string, object>? DefaultOpenTelemetryAttributes => null;
    public override Dictionary<string, object>? ParseOpenTelemetryAttributesFromApiCallDetails(ApiCallDetails callDetails) => null;

    public override bool TryGetServerErrorReason<TResponse>(TResponse response, out string? reason)
    {
        reason = null;
        return false;
    }
}
```
:::

:::{step} Use it

Pass the registration to the configuration. Pings now run, because the product and a pool that supports pings both agree.

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(pool, productRegistration: new AcmeProductRegistration())
);
```
:::

::::

## Report errors

A failed response often has a body that explains the failure. `TryGetServerErrorReason` returns that explanation, and the transport shows it in exceptions and in `DebugInformation`. For a failed status, the transport keeps the body in `ApiCallDetails.ResponseBodyInBytes`, so you can read it there.

```csharp
public override bool TryGetServerErrorReason<TResponse>(TResponse response, out string? reason)
{
    reason = null;
    if (response.ApiCallDetails.ResponseBodyInBytes is not { Length: > 0 } bytes)
        return false;

    try
    {
        reason = JsonNode.Parse(bytes)?["message"]?.GetValue<string>();
    }
    catch (JsonException)
    {
        // not JSON, for example an error page from a proxy
    }

    return reason is not null;
}
```

To give callers a parsed error, derive a class from `ErrorResponse` and override two more members. `IsErrorContentType` says which failed responses have a parseable body, and `TryExtractError` reads the stream and returns your error, or `null`. The transport puts the result in `ApiCallDetails.ProductError`. The Elasticsearch registration does this with `ElasticsearchServerError`.

```csharp
public sealed class AcmeError : ErrorResponse
{
    public string? Code { get; init; }

    public override bool HasError() => Code is not null;
}

// in the registration
public override bool IsErrorContentType(string? contentType) => IsJsonContentType(contentType);

public override ErrorResponse? TryExtractError(BoundConfiguration boundConfiguration, Stream responseStream)
{
    var code = JsonNode.Parse(responseStream)?["code"]?.GetValue<string>();
    return code is null ? null : new AcmeError { Code = code };
}
```

The transport has already buffered the body of a failed response, so reading it in `TryExtractError` does not hide it from the caller. A caller reads the error with `response.ApiCallDetails.ProductError as AcmeError`.

## Sniffing

Implement sniffing when your service can list its own nodes. Set `SupportsSniff`, build the endpoint in `CreateSniffEndpoint`, send it in `Sniff` and `SniffAsync`, and return the response together with the nodes that it listed. `SniffOrder` ranks the nodes that the transport asks first. Sniffing also needs a pool that can reseed, such as `SniffingNodePool`.

## Add response types

Register response builders for your own response types on the transport configuration with `ResponseBuilder`, or on a request. That keeps every built-in response type available. See [reading responses](../usage/reading-responses.md#build-a-typed-response).

Override `ResponseBuilders` on the registration only when the product ships response types that every user of it needs, as the Elasticsearch registration does for `ElasticsearchJsonResponse`.

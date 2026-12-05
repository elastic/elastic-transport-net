---
navigation_title: Typed endpoints
---

# Typed endpoints

A client class turns method calls into transport requests. It owns the paths, the request bodies and the response types, and it hides `PostData` and `RequestAsync` from its users.

## A small client

This client has two endpoints. Both take a `CancellationToken` and return a typed response.

```csharp
public sealed record Order(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("customer")] string Customer,
    [property: JsonPropertyName("total")] decimal Total);

[JsonSerializable(typeof(Order))]
internal partial class AcmeJsonContext : JsonSerializerContext;

public sealed class OrderResponse : TransportResponse<Order>
{
    public OrderResponse() { }

    public OrderResponse(Order body) => Body = body;

    public bool Found => ApiCallDetails.HttpStatusCode == 200 && Body is not null;
}

public sealed class AcmeClient(ITransport transport)
{
    public Task<OrderResponse> GetOrderAsync(string id, CancellationToken cancellationToken = default) =>
        transport.RequestAsync<OrderResponse>(
            new EndpointPath(HttpMethod.GET, $"/orders/{Uri.EscapeDataString(id)}"),
            postData: null,
            cancellationToken);

    public Task<StringResponse> CreateOrderAsync(Order order, CancellationToken cancellationToken = default) =>
        transport.RequestAsync<StringResponse>(
            new EndpointPath(HttpMethod.POST, "/orders"),
            PostData.Serializable(order, AcmeJsonContext.Default.Order),
            cancellationToken);
}
```

`OrderResponse` needs a builder, as described in [reading responses](../usage/reading-responses.md#build-a-typed-response). Register it on the transport configuration so that every call of the client finds it:

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .ResponseBuilder(new OrderResponseBuilder());

var client = new AcmeClient(new DistributedTransport(settings));
```

## Decisions to make

Return the response, and do not throw
:   The transport already reports failures in `ApiCallDetails`. A client that returns the response lets callers choose between checking it and setting `ThrowExceptions`.

Make the cancellation token the last parameter
:   Cancellation reaches the transport, which ends the request as `Cancelled` and leaves the node healthy.

Escape path values
:   `Uri.EscapeDataString` keeps an id with a slash or a space from changing the path.

Set per-request options in one place
:   When an endpoint needs a longer timeout or no retries, pass a `RequestConfiguration` for that endpoint only. See [configuration](../usage/configuration.md#one-request-different-settings).

Take `ITransport`, not `DistributedTransport`
:   Your tests can pass a transport that uses a virtual cluster or an in-memory invoker. See [testing](testing.md).

## Query strings

For many optional parameters, derive a class from `RequestParameters` and set values with `SetQueryString`. The extension methods that take `RequestParameters` build the final path, including the transport's global query string parameters.

## Share the transport

Create one transport for the life of the application, and register the client as a singleton:

```csharp
builder.Services.AddSingleton<ITransport>(_ => new DistributedTransport(settings));
builder.Services.AddSingleton<AcmeClient>();
```

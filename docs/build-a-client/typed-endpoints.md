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

## Scale to many endpoints

A method per endpoint, with the path and body written inside it, suits a client with a few endpoints. A client with hundreds of endpoints, such as the Elasticsearch .NET client, has each endpoint described by a request object and sends all of them through one method. A response is a plain class that the serializer reads, without a builder for each one.

A request object says what to send:

```csharp
public abstract class AcmeRequest<TParameters> where TParameters : RequestParameters, new()
{
    internal abstract HttpMethod HttpMethod { get; }
    internal abstract string Path { get; }

    public TParameters RequestParameters { get; } = new();
    public IRequestConfiguration? RequestConfiguration { get; set; }

    // null for a request without a body
    internal virtual PostData? CreateBody() => null;
}

public sealed class GetOrderParameters : RequestParameters
{
    public bool? Expand { set => SetQueryString("expand", value); }
}

public sealed class GetOrderRequest(string id) : AcmeRequest<GetOrderParameters>
{
    internal override HttpMethod HttpMethod => HttpMethod.GET;
    internal override string Path => $"/orders/{Uri.EscapeDataString(id)}";
}
```

A response says what comes back. The transport reads it with the configured serializer, so it needs no builder when the serializer can already read the type:

```csharp
public sealed class GetOrderResponse : TransportResponse
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("customer")] public string Customer { get; set; } = "";
}
```

Every client method forwards to one generic method. That method is the place for what all endpoints share:

```csharp
public sealed class AcmeClient(ITransport transport)
{
    public Task<GetOrderResponse> GetOrderAsync(GetOrderRequest request, CancellationToken cancellationToken = default) =>
        DoRequestAsync<GetOrderRequest, GetOrderResponse, GetOrderParameters>(request, cancellationToken);

    internal Task<TResponse> DoRequestAsync<TRequest, TResponse, TParameters>(TRequest request, CancellationToken cancellationToken)
        where TRequest : AcmeRequest<TParameters>
        where TResponse : TransportResponse, new()
        where TParameters : RequestParameters, new()
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = new EndpointPath(
            request.HttpMethod,
            request.RequestParameters.CreatePathWithQueryStrings(request.Path, transport.Configuration));

        return transport.RequestAsync<TResponse>(
            path, request.CreateBody(), configureActivity: null, request.RequestConfiguration, cancellationToken);
    }
}
```

The Elasticsearch .NET client does the same in its `DoRequestAsync`, and adds three things there: a one-time check of the `x-elastic-product` header, a function that adds attributes to the request's activity, and an `OnBeforeRequest` hook that sees the request, the path, the body and the configuration, and can change the body and the configuration. Its generated responses carry a `[JsonConverter]` each, so the transport deserializes them without a builder.

Two things to remember:

* A request that does not set `RequestConfiguration` uses the transport's configuration, so a per-request value is an override, not a requirement.
* Without reflection, the serializer must know every request and response type. See [Native AOT and trimming](../usage/serialization.md#native-aot-and-trimming), and give `CreateBody` the `JsonTypeInfo` overload of `PostData.Serializable`.

## Query strings

For many optional parameters, derive a class from `RequestParameters` and set values with `SetQueryString`. The extension methods that take `RequestParameters` build the final path, including the transport's global query string parameters.

## Share the transport

Create one transport for the life of the application, and register the client as a singleton:

```csharp
builder.Services.AddSingleton<ITransport>(_ => new DistributedTransport(settings));
builder.Services.AddSingleton<AcmeClient>();
```

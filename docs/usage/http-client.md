---
navigation_title: HTTP client and connections
---

# HTTP client and connections

The transport sends every request through an `IRequestInvoker`. The default, `HttpRequestInvoker`, uses `HttpClient`. This page explains how the invoker creates and reuses HTTP connections, which settings control them, and how to change them.

## How the invoker uses HttpClient

- **It reuses handlers.** The invoker creates one `HttpMessageHandler` for each distinct set of connection settings and keeps it. On .NET that handler is a `SocketsHttpHandler`, which owns the connection pool.
- **It creates a cheap `HttpClient` over that handler for each request.** The client's `Timeout` is the request's `RequestTimeout`.
- **It recycles connections.** `PooledConnectionLifetime` is `DnsRefreshTimeout` (5 minutes by default), so a connection looks up DNS again after that time. A connection that is idle for a minute closes.
- **It turns on TCP keep-alive** for every connection, so a half-open connection to a dead node does not stay in the pool.
- **It reads the response headers first.** The body stays on the connection until your response type reads it. See [reading responses](reading-responses.md).

A new handler, and so a new connection pool, appears when a request has different connection settings: another proxy, another client certificate, another `EnableHttpCompression`, or another `DnsRefreshTimeout`. Keep those settings on the transport and not on single requests. A request-level setting that changes them splits the pool.

## Lifetime

Create one transport for each cluster and keep it for the life of your application. The transport holds the node pool, the node health and the connection pools, so a new transport for each request throws away all three.

The `ITransportConfiguration` owns the node pool and the invoker. Dispose the configuration when you stop using the transport:

```csharp
using var configuration = new TransportConfigurationDescriptor(pool);
var transport = new DistributedTransport(configuration);
```

## Connection settings

| Setting | Effect | Default |
|---|---|---|
| `ConnectionLimit` | The most connections to one server | no limit |
| `DnsRefreshTimeout` | How long a pooled connection lives before it is replaced | 5 minutes |
| `EnableTcpKeepAlive` | The time and the interval of the keep-alive probes | on |
| `EnableHttpCompression` | Compress request bodies, and accept compressed responses | on |
| `Proxy`, `DisableAutomaticProxyDetection` | Send requests through a proxy, or never look one up | none set |

## Secure connections

Use `CertificateFingerprint` for a server with a self-signed certificate, such as a new local cluster. The value is the SHA-256 fingerprint of the certificate as a hex string. Colons are optional.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .CertificateFingerprint("0A:1B:2C:3D:4E:5F:60:71:82:93:A4:B5:C6:D7:E8:F9:0A:1B:2C:3D:4E:5F:60:71:82:93:A4:B5:C6:D7:E8:F9");
```

For your own rules, use `ServerCertificateValidationCallback`. For mutual TLS, pass `ClientCertificate` or `ClientCertificates`.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .ServerCertificateValidationCallback((sender, certificate, chain, errors) => errors == SslPolicyErrors.None)
    .ClientCertificate("client.pfx")
    .Proxy(new Uri("http://proxy.internal:3128"), "user", "password");
```

::::{warning}
A callback that always returns `true` turns off certificate validation. Use it only on a development machine.
::::

## Customize the handler

`HttpRequestInvoker` takes a function that receives the handler it created and returns the handler to use. Use it to add a `DelegatingHandler`, or to change a `SocketsHttpHandler` setting that the transport does not expose. The function runs once for each handler, not for each request.

```csharp
public sealed class BearerTokenHandler(Func<string> token) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        return base.SendAsync(request, cancellationToken);
    }

    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token());
        return base.Send(request, cancellationToken);
    }
}

var invoker = new HttpRequestInvoker((handler, boundConfiguration) =>
{
    if (handler is SocketsHttpHandler sockets)
        sockets.EnableMultipleHttp2Connections = true;

    return new BearerTokenHandler(() => tokenProvider.Current) { InnerHandler = handler };
});

var transport = new DistributedTransport(new TransportConfigurationDescriptor(pool, invoker));
```

Implement both `SendAsync` and `Send`. The transport calls `Send` for the synchronous methods, such as `Get` and `Post`.

## Use IHttpClientFactory

An application that already uses `IHttpClientFactory` can send transport requests through a named client. That gives the transport the same handler pipeline, lifetime management and resilience handlers as the rest of the application.

The `Elastic.Transport.Extensions.Http` package does the wiring. `AddElasticTransportHttpClient` adds a named client and returns its builder, so you chain handlers on it. `CreateElasticHttpRequestInvoker` makes the invoker that sends through that client. `AddStandardResilienceHandler` comes from the `Microsoft.Extensions.Http.Resilience` package.

```shell
dotnet add package Elastic.Transport.Extensions.Http
```

```csharp
builder.Services
    .AddElasticTransportHttpClient()
    .AddStandardResilienceHandler();

builder.Services.AddElasticTransport(provider =>
    new TransportConfigurationDescriptor(pool, provider.CreateElasticHttpRequestInvoker()));
```

The primary handler of the named client is built from the transport's own connection settings, so the compression, `ConnectionLimit`, `Proxy`, certificate and `DnsRefreshTimeout` settings of the transport still apply. The client's handler lifetime is infinite, because that primary handler replaces its own connections after `DnsRefreshTimeout`. Set another lifetime on the returned builder when you want the factory to rotate the handler.

Without the package, the same is three lines. `IHttpMessageHandlerFactory` hands out the named client's handler pipeline, and the invoker uses it in place of its own handler. Configure the primary handler of the client yourself, because the transport no longer builds it:

```csharp
builder.Services
    .AddHttpClient("elastic")
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    .AddStandardResilienceHandler();

builder.Services.AddSingleton<ITransport>(provider =>
{
    var handlers = provider.GetRequiredService<IHttpMessageHandlerFactory>();

    var invoker = new HttpRequestInvoker(_ => handlers.CreateHandler("elastic"));

    return new DistributedTransport(new TransportConfigurationDescriptor(pool, invoker));
});
```

What changes when the factory owns the handler, with or without the package:

- **Connection settings move to the named client, unless you use the package.** Without the package, the transport's `ConnectionLimit`, `Proxy`, certificate settings and `DnsRefreshTimeout` no longer apply, because the transport no longer creates the handler. Set them on the primary handler, and set `AutomaticDecompression` there too.
- **Do not stack a second timeout.** The transport's `RequestTimeout` stays in force. A resilience handler adds its own timeouts, so choose values that agree with `RequestTimeout` and `MaxRetryTimeout`.
- **.NET Framework has no handler pipeline.** The transport sends with `HttpWebRequest` there, so the factory has no effect, and the package targets .NET 8 and later.
- **Retries happen twice.** The transport already fails over between nodes. A retry policy in the pipeline repeats a request on the same node, so keep it for transient errors only, or leave it out.

## Replace the invoker

When `HttpClient` is not what you want to send with, implement `IRequestInvoker` yourself. It has two methods, `Request` and `RequestAsync`, and a `ResponseFactory`. `InMemoryRequestInvoker` is a complete small example, and [testing](../build-a-client/testing.md) shows how to use it.

---
navigation_title: Dependency injection and logging
---

# Dependency injection and logging

`Elastic.Transport` has no dependency on `Microsoft.Extensions.*`. You register the transport with the container yourself, and you log through a callback. This page shows both.

## Register the transport

Register the transport as a singleton. The container disposes the configuration when the application stops.

```csharp
builder.Services.AddSingleton<ITransportConfiguration>(_ =>
    new TransportConfigurationDescriptor(
        new StaticNodePool([new Uri("http://es-1:9200"), new Uri("http://es-2:9200")]),
        productRegistration: ElasticsearchProductRegistration.Default
    ).Authentication(new ApiKey(builder.Configuration["Elastic:ApiKey"]!)));

builder.Services.AddSingleton<ITransport>(provider =>
    new DistributedTransport(provider.GetRequiredService<ITransportConfiguration>()));
```

A client class that takes `ITransport` in its constructor, such as the one in [typed endpoints](../build-a-client/typed-endpoints.md), then gets the shared transport.

For several clusters, register each transport under a key with `AddKeyedSingleton<ITransport>("logs", ...)` and inject it with `[FromKeyedServices("logs")]`.

## Log requests

The transport reports what it did through callbacks, not through `ILogger`. `OnRequestCompleted` runs after every request with its `ApiCallDetails`, which includes the audit trail. Write a function that turns it into a log entry.

```csharp
builder.Services.AddSingleton<ITransportConfiguration>(provider =>
{
    var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("Elastic.Transport");

    return new TransportConfigurationDescriptor(new Uri("http://localhost:9200"))
        .OnRequestCompleted(details =>
        {
            var failedAttempts = details.AuditTrail?.Count(audit =>
                audit.Event is AuditEvent.BadResponse or AuditEvent.BadRequest or AuditEvent.PingFailure) ?? 0;

            logger.Log(
                details.HasSuccessfulStatusCode ? LogLevel.Debug : LogLevel.Warning,
                "{Method} {Uri} answered {Status} after {FailedAttempts} failed attempts",
                details.HttpMethod, details.Uri, details.HttpStatusCode, failedAttempts);
        });
});
```

A request that failed over still succeeds, so log the failed attempts from the audit trail, as the example does. A log of the status code alone hides a node that is going down.

The callback runs on the request's thread and delays the response. Keep it short, and do not block in it.

## Traces and metrics

`Elastic.Transport` emits an `ActivitySource` and a `Meter` that are both named `Elastic.Transport`. They need no registration with the transport. Subscribe to them in your OpenTelemetry setup. See [diagnostics](diagnostics.md) and [metrics](metrics.md).

## Use IHttpClientFactory

To send the transport's requests through a named `HttpClient` pipeline, see [use IHttpClientFactory](http-client.md#use-ihttpclientfactory).

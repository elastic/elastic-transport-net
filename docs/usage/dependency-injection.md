---
navigation_title: Dependency injection and logging
---

# Dependency injection and logging

`Elastic.Transport` has no dependency on `Microsoft.Extensions.*`. The `Elastic.Transport.Extensions.DependencyInjection` package registers the transport with the container, reads its settings from configuration and logs through `ILogger`. Without the package you do the same by hand, as shown further down.

## Use the package

```shell
dotnet add package Elastic.Transport.Extensions.DependencyInjection
```

Register the transport from a configuration section:

```csharp
builder.Services.AddElasticTransport(builder.Configuration.GetSection("Elastic"));
```

```json
{
  "Elastic": {
    "Nodes": [ "https://es-1:9200", "https://es-2:9200" ],
    "ApiKey": "...",
    "RequestTimeout": "00:00:30",
    "MaximumRetries": 3
  }
}
```

The registration adds a singleton `ITransportConfiguration` and a singleton `ITransport`. The container disposes the configuration, which disposes the node pool and the request invoker, when the application stops. A client class that takes `ITransport`, such as the one in [typed endpoints](../build-a-client/typed-endpoints.md), gets the shared transport.

Set exactly one of `Uri`, `Nodes` or `CloudId`. One node gives a `SingleNodePool`, several give a `StaticNodePool`, and `"Sniffing": true` gives a `SniffingNodePool`. A `CloudId` needs an `ApiKey` or a `Username` and `Password`. The other keys are the settings of the same name on `TransportConfigurationDescriptor`:

| Key | Type |
|---|---|
| `RequestTimeout`, `PingTimeout`, `DeadTimeout`, `MaxDeadTimeout`, `MaxRetryTimeout`, `DnsRefreshTimeout`, `SniffLifeSpan` | Time span, such as `00:00:30` |
| `MaximumRetries`, `ConnectionLimit` | Whole number |
| `EnableHttpCompression`, `DisableAuditTrail`, `DisablePing`, `DisableMetaHeader`, `ThrowExceptions`, `SniffOnStartup`, `SniffOnConnectionFault` | `true` or `false` |
| `CertificateFingerprint`, `Proxy` | Text, and an absolute URI for the proxy |
| `DisableLogging` | `true` to turn the `ILogger` adapter off |

A key that the transport does not know is an error, so a misspelled `RequestTimout` fails at start-up and does not pass in silence. The package reads the keys by hand, without the reflection of the configuration binder, so it works in a trimmed or native AOT application.

### Keep API keys out of the file

Do not commit an API key or a password to `appsettings.json`. The transport reads the section from whatever configuration providers the application has, so a secret comes from a provider that is not in source control, under the same key.

In development, use [user secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets). They live in your user profile, outside the repository:

```shell
dotnet user-secrets init
dotnet user-secrets set "Elastic:ApiKey" "<your API key>"
```

`WebApplication.CreateBuilder` and `Host.CreateApplicationBuilder` load user secrets in the `Development` environment, and the key `Elastic:ApiKey` is then the `ApiKey` of the same section as the nodes in `appsettings.json`. In another environment, the secrets are not loaded. A project that does not use the default builder adds them with `AddUserSecrets<Program>()`. User secrets are plain text on your machine: they keep a key out of git, and they are not a store for production.

In production, set an environment variable, with `__` for the `:`:

```shell
Elastic__ApiKey=<your API key>
```

The environment variable wins over `appsettings.json`. A secret store such as Azure Key Vault works the same way: add its configuration provider, and name the secret `Elastic--ApiKey`.

The same goes for `Username`, `Password` and `CloudId`. A configuration that sets a `CloudId` and no credentials fails at start-up with a message that says so.

Change what the file cannot say with the second argument, which also receives the services:

```csharp
builder.Services.AddElasticTransport(
    builder.Configuration.GetSection("Elastic"),
    (provider, descriptor) => descriptor.ServerCertificateValidationCallback(provider.GetRequiredService<MyValidator>().Validate),
    productRegistration: ElasticsearchProductRegistration.Default);
```

For a single node, use `AddElasticTransport(new Uri("http://localhost:9200"))`. For a node pool, request invoker or serializer of your own, create the configuration yourself:

```csharp
builder.Services.AddElasticTransport(provider =>
    new TransportConfigurationDescriptor(pool, new HttpRequestInvoker(_ => handlers.CreateHandler("elastic"))));
```

To read the settings from a file and still send requests your own way, as with [`IHttpClientFactory`](http-client.md#use-ihttpclientfactory), use `ToTransportConfiguration`:

```csharp
builder.Services.AddElasticTransport(provider =>
    builder.Configuration.GetSection("Elastic").ToTransportConfiguration(invoker: provider.CreateElasticHttpRequestInvoker()));
```

A package that wraps the transport and keeps settings of its own in the same section passes the names of those keys. The transport accepts them, without regard to case, and reads the rest as usual. Any other unknown key is still an error:

```csharp
var descriptor = section.ToTransportConfiguration(additionalKeys: ["NodeType", "BatchSize"]);
var batchSize = section["BatchSize"];
```

For several clusters, register each under a key and inject it with `[FromKeyedServices]`:

```csharp
builder.Services
    .AddKeyedElasticTransport("orders", builder.Configuration.GetSection("Elastic:Orders"))
    .AddKeyedElasticTransport("audit", builder.Configuration.GetSection("Elastic:Audit"));

public sealed class OrderClient([FromKeyedServices("orders")] ITransport transport) { }
```

### Log shippers must set `DisableLogging`

The adapter logs through `ILogger`. A component that ships the application's logs, such as a Serilog sink, an NLog target or an `ILoggerProvider`, must not use it. A failing request would be logged to the logger that ships it, which sends another request, and so on. If the transport is used to ship logs, set `DisableLogging: true` in the section, or do not call `LogWith` on the descriptor:

```json
{
  "Elastic": {
    "Nodes": [ "https://es-1:9200" ],
    "ApiKey": "...",
    "DisableLogging": true
  }
}
```

### What the package logs

The transport logs to the `Elastic.Transport` category, through `LogWith`, which you can also call on a descriptor of your own:

| Event | Level | When |
|---|---|---|
| `RequestCompleted` (1) | `Debug`, or `Warning` when the request failed | After every request, with the method, URI, status and the number of failed attempts |
| `NodeMarkedDead` (2) | `Warning` | A node leaves the rotation after a failure |
| `NodeRecovered` (3) | `Information` | A node that was out answers and is back |

A level that is off costs a level check and no allocation. See [follow node health](diagnostics.md#follow-node-health) for the callback behind the node events.

## Without the package

The same registration by hand follows. It is also what to do when you need something the package does not offer.

### Register the transport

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

### Log requests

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

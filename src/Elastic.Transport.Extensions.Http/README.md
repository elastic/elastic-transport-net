# Elastic.Transport.Extensions.Http

Sends [`Elastic.Transport`](https://www.nuget.org/packages/Elastic.Transport) requests through `IHttpClientFactory`.

```csharp
builder.Services
    .AddElasticTransportHttpClient()      // a named client; its primary handler uses the transport's connection settings
    .AddStandardResilienceHandler();      // any handler of the pipeline

builder.Services.AddElasticTransport(provider =>
    new TransportConfigurationDescriptor(pool, provider.CreateElasticHttpRequestInvoker()));
```

`AddElasticTransport` is from `Elastic.Transport.Extensions.DependencyInjection`. Without it, register an `ITransportConfiguration` yourself.

See the [documentation](https://elastic.github.io/elastic-transport-net/usage/http-client/) for what changes when the factory owns the handler.

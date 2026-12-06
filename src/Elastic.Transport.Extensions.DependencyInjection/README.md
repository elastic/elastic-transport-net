# Elastic.Transport.Extensions.DependencyInjection

Registers [`Elastic.Transport`](https://www.nuget.org/packages/Elastic.Transport) with `Microsoft.Extensions.DependencyInjection`.

```csharp
builder.Services.AddElasticTransport(builder.Configuration.GetSection("Elastic"));
```

```json
{
  "Elastic": {
    "Nodes": [ "https://es-1:9200", "https://es-2:9200" ],
    "ApiKey": "...",
    "RequestTimeout": "00:00:30"
  }
}
```

- A singleton `ITransportConfiguration` and `ITransport`, disposed by the container.
- Settings from `IConfiguration`, read without reflection, so it works with trimming and native AOT. An unknown key is an error.
- Keyed transports for several clusters: `AddKeyedElasticTransport`.
- Requests and node changes logged to `ILogger` under the `Elastic.Transport` category.

See the [documentation](https://elastic.github.io/elastic-transport-net/usage/dependency-injection/) for the keys, the overloads and the log events.

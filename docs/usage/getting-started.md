---
navigation_title: Get started
---

# Get started

This page installs the package, sends a request and reads the response. It takes about five minutes.

::::{stepper}

:::{step} Install the package

```shell
dotnet add package Elastic.Transport
```

The package targets `netstandard2.0`, `net462`, `net8.0`, `net10.0` and `net11.0`.
:::

:::{step} Create a transport

A `TransportConfiguration` says where the cluster is. A `DistributedTransport` uses the configuration to send requests. Create one transport for the life of your application and share it: it holds the node pool, the node health and the connections.

```csharp
using Elastic.Transport;

var configuration = new TransportConfiguration(new Uri("http://localhost:9200"));
var transport = new DistributedTransport(configuration);
```
:::

:::{step} Send a request

The type argument is the response type. It decides what you get back. `StringResponse` gives you the body as a string.

```csharp
var response = await transport.GetAsync<StringResponse>("/");

Console.WriteLine(response.ApiCallDetails.HttpStatusCode); // 200
Console.WriteLine(response.Body);
```
:::

:::{step} Check the outcome

A failed request does not throw by default. Check `ApiCallDetails` before you use the body.

```csharp
if (!response.ApiCallDetails.HasSuccessfulStatusCode)
{
    Console.WriteLine(response.ApiCallDetails.DebugInformation);
    return;
}
```

See [failures and cancellation](../concepts/failures-and-cancellation.md) for the other option, `ThrowExceptions`.
:::

::::

## Send a body

Pass a `PostData` to `PostAsync` or `PutAsync`. A string or a byte array converts to `PostData` implicitly.

```csharp
var response = await transport.PostAsync<StringResponse>(
    "/my-index/_search",
    """{ "query": { "match": { "title": "hello" } } }"""
);
```

[Request bodies](request-bodies.md) describes every kind of body.

## Send to several nodes

Pass a node pool instead of a single URL. The transport spreads requests over the nodes and fails over when one is down.

```csharp
var pool = new StaticNodePool([
    new Uri("http://es-1:9200"),
    new Uri("http://es-2:9200"),
    new Uri("http://es-3:9200"),
]);

var transport = new DistributedTransport(new TransportConfiguration(pool));
```

See [node pools](../concepts/node-pools.md) to choose one.

## Talk to Elasticsearch

The default transport knows no product. To ping nodes and sniff the cluster, and to parse Elasticsearch errors, use `ElasticsearchConfiguration`. It adds the Elasticsearch product registration and accepts a URL, a node pool or a Cloud ID.

```csharp
var transport = new DistributedTransport(
    new ElasticsearchConfiguration(new Uri("https://my-cluster:9200"), new ApiKey("<api key>"))
);

var health = await transport.GetAsync<ElasticsearchJsonResponse>("/_cluster/health");
Console.WriteLine(health.Get<string>("status"));
```

## Next steps

- [Configuration](configuration.md): timeouts, headers, authentication and TLS.
- [Response types](response-types.md): choose what a call returns.
- [Why a transport](../concepts/why-a-transport.md): what the transport does for you.

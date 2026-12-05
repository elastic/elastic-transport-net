---
navigation_title: Testing
---

# Testing a client

You can test a client at three levels. Each uses a different part of the library, and each answers a different question.

| You want to know | Use | Needs a server |
|---|---|:-:|
| Does my client build the right request and read the response? | `InMemoryRequestInvoker` | no |
| How does the transport behave when nodes fail? | `Elastic.Transport.VirtualizedCluster` | no |
| Does it work against the real service? | An integration test | yes |

## Test one call with an in-memory invoker

`InMemoryRequestInvoker` replaces `HttpClient`. It returns the bytes and the status code that you give it, and it records nothing on the network.

```csharp
var invoker = new InMemoryRequestInvoker(
    """{ "id": "42", "customer": "ada", "total": 12.5 }"""u8.ToArray(), statusCode: 200);

var settings = new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://localhost:9200")), invoker)
    .ResponseBuilder(new OrderResponseBuilder());

var client = new AcmeClient(new DistributedTransport(settings));
var response = await client.GetOrderAsync("42");

Assert.True(response.Found);
Assert.Equal("ada", response.Body.Customer);
```

The constructor also takes an `Exception` to throw, a content type and response headers, so you can test the unhappy paths of your client.

## Test failover with a virtual cluster

`Elastic.Transport.VirtualizedCluster` is a separate package. It builds a cluster of virtual nodes with rules for how each one answers pings, sniffs and calls. The transport runs for real. Only the network is replaced.

```shell
dotnet add package Elastic.Transport.VirtualizedCluster
```

This test says that a node answers `503` once, and then the cluster recovers. The transport must fail over, and the caller must see a success.

```csharp
var cluster = Virtual.Elasticsearch
    .Bootstrap(3)
    .ClientCalls(r => r.OnPort(9200).Fails(TimesHelper.Once, 503))
    .ClientCalls(r => r.SucceedAlways())
    .StaticNodePool()
    .Settings(s => s.DisablePing());

var response = cluster.ClientCall();

Assert.True(response.ApiCallDetails.HasSuccessfulStatusCode);
Assert.Equal(2, response.ApiCallDetails.AuditTrail!.Count);
```

Rules choose what happens, and for which node:

`ClientCalls`, `Ping`, `Sniff`
:   Rules for API calls, pings and sniffs. A rule can `Succeed`, `Fail` or take time, a given number of times or always, and it can be limited to a port with `OnPort`.

Node pool methods
:   `StaticNodePool`, `SniffingNodePool`, `StickyNodePool` and `StickySniffingNodePool` choose the pool.

`Auditor`
:   Runs a sequence of calls and asserts the exact audit events for each one. The transport's own tests use it. See the [package README](https://github.com/elastic/elastic-transport-net/tree/main/src/Elastic.Transport.VirtualizedCluster).

::::{note}
The virtual cluster models the Elasticsearch product. It is the right tool to test the transport's failover and your pool and timeout settings. To test the rules of a product registration of your own, call the registration's members directly, or use the in-memory invoker.
::::

## Make time pass

Dead nodes come back after a deadline. `ChangeTime` moves the virtual cluster's clock, so a test does not wait a minute and a half for a node to resurrect.

```csharp
cluster.ChangeTime(now => now.AddMinutes(5));
```

---
navigation_title: Node pools
---

# Node pools

A node pool is the transport's picture of the cluster: a list of nodes and the order in which to use them. You choose a pool type when you create the configuration. The pool type decides how requests spread, whether the transport pings, and whether it can learn about new nodes.

## Choose a pool

| Pool | Use it when | Spreads load | Pings | Learns new nodes |
|---|---|:-:|:-:|:-:|
| `SingleNodePool` | One URL: a local node, a load balancer, or Elastic Cloud | no | no | no |
| `StaticNodePool` | You know every node and the list does not change | round robin | yes | no |
| `SniffingNodePool` | The cluster can grow or shrink and the nodes are reachable by address | round robin | yes | yes |
| `StickyNodePool` | You want one node while it is healthy, and a fallback when it is not | no, one node | yes | no |
| `StickySniffingNodePool` | The same, and the pool learns about new nodes | no, one node | yes | yes |
| `CloudNodePool` | You have a Cloud ID | no | no | no |

`SingleNodePool` is what you get when you pass a single `Uri` to `TransportConfiguration`.

```csharp
// one URL
var single = new TransportConfiguration(new Uri("http://localhost:9200"));

// three known nodes, round robin
var pool = new StaticNodePool([
    new Uri("http://es-1:9200"),
    new Uri("http://es-2:9200"),
    new Uri("http://es-3:9200"),
]);
var staticPool = new TransportConfiguration(pool);
```

::::{note}
Pings and sniffs are decisions of the pool *and* of the product. A pool can support them, and the [product registration](../build-a-client/product-registration.md) must also implement them. The default product registration does neither, so pings and sniffs start working when you pass `ElasticsearchProductRegistration` or a registration of your own.
::::

## How a pool hands out nodes

A pool does not give the transport a fixed list. On each request the transport asks the pool for a *view*: an ordered sequence of the nodes worth trying right now.

- A **static** pool rotates its alive nodes, so successive requests start on different nodes.
- A **sticky** pool puts the first alive node first every time, so traffic stays on one node.
- A node that is dead and whose back-off period has not ended is left out of the view.
- When every node is dead, the pool offers them again anyway. A request that fails fast is worse than a request that tries a node that may have recovered.

The transport walks the view until a node answers or the budget runs out. See [the request pipeline](request-pipeline.md).

## Sniffing

To sniff is to ask the cluster for its node list. The transport sends `GET _nodes/http,settings` to a node, reads the node addresses from the answer, and reseeds the pool. A sniff happens at three moments:

- On the first request, when `SniffOnStartup` is on. The default is on for pools that support it.
- After a node fails, when `SniffOnConnectionFault` is on. The default is on.
- When the cluster information is older than `SniffLifeSpan`. The default is one hour.

Sniffing needs the addresses that the nodes report to be reachable from your application. Behind a load balancer or in a container network they often are not, so use a `SingleNodePool` or a `StaticNodePool` there.

## Filtering nodes

A node predicate removes nodes from the calls that carry your requests. The product registration has one: the Elasticsearch registration skips master-eligible nodes that hold no data, which it learns from a sniff. You can add your own predicate to the configuration.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .NodePredicate(node => node.Uri.Port != 9300);
```

## Writing your own pool

Derive from `NodePool` (or from `StaticNodePool` for a smaller change) and implement `CreateView`. A `StickyNodePool` is a good example of how little that takes.

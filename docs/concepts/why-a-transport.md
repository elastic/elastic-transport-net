---
navigation_title: Why a transport
---

# Why a transport

{{es}} is a distributed system. A deployment is a cluster of nodes, and any node can accept a request and route it to the data it needs. That design gives you capacity and availability, but it moves a problem to the client: the client must talk to a changing set of servers, not to one address.

## What goes wrong with one address

Consider a client that sends every request to `http://es-1:9200`.

- When `es-1` restarts for an upgrade, every request fails, although two other nodes are healthy.
- When you add `es-4` for capacity, the client never uses it.
- When `es-1` is slow, every request is slow, and no retry helps because the retry goes to the same node.

Each of these problems has the same cause. The client treats a cluster as a server.

## What the transport does

The transport owns the relation between your application and the nodes. It does six things:

Spread requests over nodes
:   A [node pool](node-pools.md) holds the nodes. The transport asks the pool for the next node on each request, so the load spreads.

Fail over
:   When a node cannot answer, the transport marks it dead and sends the same request to the next node, within a time and attempt budget that you set. See [the request pipeline](request-pipeline.md).

Remember which nodes are healthy
:   A dead node leaves rotation for a back-off period. When the period ends, the transport pings the node before it sends real traffic. See [node health](node-health.md).

Discover the cluster
:   A sniff asks the cluster which nodes exist, and the pool updates itself. New nodes get traffic, and removed nodes stop receiving it.

Report what happened
:   Every response carries an [audit trail](../usage/diagnostics.md) that lists each node tried and each answer. The transport also emits [metrics](../usage/metrics.md).

Turn bytes into objects
:   The transport serializes request bodies and builds [response objects](../usage/response-types.md) from the HTTP stream.

## What the transport does not do

The transport fails over quickly and in constant time. It does not implement long retry schedules with growing delays. Those belong in the product or library that uses the transport, because only the product knows which operations are safe to repeat.

The transport also does not know any API. It does not know what `_search` is or what a document looks like. A [client](../build-a-client/index.md) adds that knowledge, and a [product registration](../build-a-client/product-registration.md) tells the transport the few product rules that it needs, such as how to ping a node.

## A request in one paragraph

You call `transport.GetAsync<T>(path)`. The transport binds your configuration to the request, then asks the pool for a node. It sends the request through the request invoker. When the node answers with a success or with a known error such as a `404`, the transport builds the response and returns it. When the node does not answer, or answers with a `502`, `503` or `504`, the transport marks the node dead and asks for the next node. The request ends when a node answers or when the budget runs out. [The request pipeline](request-pipeline.md) draws each step.

## Where to go next

- [Node pools](node-pools.md) explains how the transport holds the cluster.
- [Get started](../usage/getting-started.md) sends the first request.

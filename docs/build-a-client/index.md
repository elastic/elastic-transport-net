---
navigation_title: Build a client
---

# Build a client on the transport

The transport knows clusters and not APIs. A client adds the API: typed methods, request objects and response objects. The .NET client for {{es}} is one such client, and you can write one for any HTTP service that runs as a cluster, or for a service that has one URL and needs the transport's failover, diagnostics and serialization anyway.

## What you build

```mermaid
flowchart TD
    user["Your users call<br/>client.GetOrder(id)"] --> client["Your client class<br/>typed endpoints and responses"]
    client --> transport["DistributedTransport<br/>from Elastic.Transport"]
    registration["Your ProductRegistration<br/>the rules of your product"] -. configures .-> transport
    transport --> service["Your service, on one or more nodes"]
```

Read the diagram from top to bottom. Your users call a typed method. Your client class turns the call into a path, a body and a response type, and hands them to the transport. The transport does the networking. Your *product registration* sits beside the transport and tells it the rules of your product: what a healthy node looks like, which status codes mean success, and how to read an error.

## The three pieces

1. [A product registration](product-registration.md) teaches the transport about your product. You write this once.
2. [Typed endpoints](typed-endpoints.md) wrap `transport.RequestAsync` in methods with request and response types.
3. [Testing](testing.md) runs your client against a virtual cluster, with no server, and checks how it behaves when nodes fail.

## When you need a registration

You can skip a registration when you only send requests and read responses. The default registration treats every `2xx` as success, does not ping, and does not sniff. Write your own when you need one of these:

- Pings, so a recovering node is checked before it gets real traffic.
- Sniffing, so the pool learns the nodes from the service.
- Your own error format, so failed responses carry a parsed error.
- A content type for your product, such as a vendor media type.
- Client meta headers or trace attributes that identify your client.

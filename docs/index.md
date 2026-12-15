---
navigation_title: Elastic Transport .NET
---

# Elastic.Transport

`Elastic.Transport` is the layer that sends HTTP requests to a cluster on behalf of a .NET client. It chooses a node, retries on another node when one fails, and turns the HTTP response into a .NET object. The .NET clients for {{es}} are built on it, and you can use it directly or build a client of your own on top of it.

A cluster is many servers. Servers restart, crash and join while your application runs. The transport hides that from the code that calls it: your code asks for `GET /my-index/_search`, and the transport finds a node that answers.

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(new Uri("http://localhost:9200"))
);

var response = await transport.GetAsync<StringResponse>("/");
Console.WriteLine(response.Body);
```

## Where the transport sits

```mermaid
flowchart TD
    app["Your application"] --> client["A client<br/>typed endpoints, for example Elastic.Clients.Elasticsearch"]
    client --> transport["DistributedTransport<br/>nodes, retries, health, serialization"]
    transport --> invoker["IRequestInvoker<br/>one HTTP request to one node"]
    invoker --> http["HttpClient"]
    http --> n1["Node 1"]
    http --> n2["Node 2"]
    http --> n3["Node 3"]
```

Read the diagram from top to bottom. A client knows what the API looks like: endpoints, parameters and request types. The transport knows what a cluster looks like: which nodes exist, which are healthy, and what to do when a call fails. The request invoker knows how to send one HTTP request. Each layer has one job, and you can replace the one you need to.

## Start here

::::{card-group}

:::{link-card}
title: Why a transport
link: /concepts/why-a-transport.md
description: What problems a client has to solve when the server is a cluster, and which ones the transport solves for you.
:::

:::{link-card}
title: Get started
link: /usage/getting-started.md
description: Install the package, send a request and read the response.
:::

:::{link-card}
title: Build a client on the transport
link: /build-a-client/index.md
description: Register a product, add typed endpoints and test without a cluster.
:::

:::{link-card}
title: Upgrade to 2.0
link: /migration-2.0.md
description: The checklist, the behaviour changes and the API changes.
:::

::::

## What is in these docs

Concepts
:   How the transport thinks about a cluster: [why it exists](concepts/why-a-transport.md), [node pools](concepts/node-pools.md), [node health](concepts/node-health.md), [the request pipeline](concepts/request-pipeline.md) and [failures and cancellation](concepts/failures-and-cancellation.md).

Using the transport
:   [Get started](usage/getting-started.md), [configuration](usage/configuration.md), [request bodies](usage/request-bodies.md), [response types](usage/response-types.md), [reading responses](usage/reading-responses.md), [serialization](usage/serialization.md), [zero-copy pipes](usage/pipe-streaming.md), [HTTP client and connections](usage/http-client.md), [the Elastic Agent HTTP endpoint](usage/elastic-agent-endpoint.md), [dependency injection and logging](usage/dependency-injection.md), [diagnostics](usage/diagnostics.md) and [metrics](usage/metrics.md).

Building on the transport
:   [Build a client](build-a-client/index.md): [a product registration](build-a-client/product-registration.md), [typed endpoints](build-a-client/typed-endpoints.md) and [testing](build-a-client/testing.md).

Upgrading
:   [What is new in 2.0](whats-new-2.0.md), [moving from 1.x to 2.0](migration-2.0.md) and the [release notes](release-notes/index.md).

The package is [`Elastic.Transport`](https://www.nuget.org/packages/Elastic.Transport) on NuGet. The source is in the [elastic-transport-net](https://github.com/elastic/elastic-transport-net) repository.

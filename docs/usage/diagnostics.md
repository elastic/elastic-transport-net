---
navigation_title: Diagnostics
---

# Diagnostics

When a request does something unexpected, the transport has the evidence. Every response records what the transport did, and the transport emits traces and [metrics](metrics.md) for monitoring.

## Read the audit trail

`ApiCallDetails.AuditTrail` lists each step of the request: which node, which event, and when. `DebugInformation` prints the trail with the request details.

```csharp
var response = await transport.GetAsync<StringResponse>("/my-index/_search");

foreach (var audit in response.ApiCallDetails.AuditTrail ?? [])
    Console.WriteLine($"{audit.Event} {audit.Node?.Uri} {audit.Started:HH:mm:ss.fff}");

Console.WriteLine(response.ApiCallDetails.DebugInformation);
```

The common events:

| `AuditEvent` | Meaning |
|---|---|
| `SniffOnStartup`, `SniffOnFail`, `SniffOnStaleCluster` | The reason for a sniff |
| `SniffSuccess`, `SniffFailure` | The result of a sniff |
| `PingSuccess`, `PingFailure` | The result of a ping |
| `HealthyResponse` | A node answered and the answer was acceptable |
| `BadResponse` | A node answered with a failure status |
| `BadRequest` | No answer arrived |
| `Resurrection` | A dead node is offered again |
| `AllNodesDead` | Every node is dead, so the pool offers them all |
| `MaxRetriesReached`, `MaxTimeoutReached` | The budget ended the request |
| `NoNodesAttempted` | Every node was filtered out |
| `FailedOverAllNodes` | Every node was tried and failed |
| `CancellationRequested` | You cancelled the request |

[The worked example](../concepts/request-pipeline.md#a-worked-example) shows a real trail.

The trail costs a small allocation for each request. `DisableAuditTrail` turns it off for a transport or one request.

## See the request and response bytes

By default the transport does not keep the bodies. `EnableDebugMode` keeps the bytes and the audit trail, pretty-prints JSON, and can call a function when each request completes.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .EnableDebugMode(details => Console.WriteLine(details.DebugInformation));
```

`OnRequestCompleted` calls a function with the `ApiCallDetails` of every request, without turning on the other debug features. Use it for logging.

## Follow node health

`OnNodeStateChanged` calls a function each time a node leaves the rotation after a failure (`MarkedDead`) and each time a node that was out answers again (`Recovered`). Each call carries the node, when a dead node is next tried (`DeadUntil`) and the number of failed attempts in a row.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .OnNodeStateChanged(change => logger.LogWarning(
        "Node {Node} {Kind}, failed attempts {Attempts}, retry at {Until}",
        change.Node.Uri, change.Kind, change.FailedAttempts, change.DeadUntil));
```

The function runs inline on the thread of the request that found out, so keep it quick. The transport ignores what it throws. A node answering that was never out of rotation is not reported, and neither are sniffed nodes: the audit trail and the [metrics](metrics.md) cover those.

## Trace requests

The transport has an `ActivitySource` named `Elastic.Transport`. Each request starts an activity, and the product registration adds its own attributes to it. Subscribe with OpenTelemetry:

```csharp
builder.Services.AddOpenTelemetry().WithTracing(t => t.AddSource(Elastic.Transport.Diagnostics.OpenTelemetry.ElasticTransportActivitySourceName));
```

With no listener, no activity is created.

## Measure

[Metrics](metrics.md) describes the `Elastic.Transport` meter: request duration with the outcome, attempts, dead nodes, and ping and sniff results.

## Common questions

A request is slow
:   Look at the audit trail for pings and failed nodes. A dead node costs one connection timeout before the request moves on. Lower `PingTimeout` or `RequestTimeout` if the wait is the problem.

A request failed with no status code
:   `ApiCallDetails.OriginalException` holds the reason, for example a refused connection or a TLS failure.

A node is never used
:   Check `NodePredicate`, and check whether the node is dead. The `elastic.transport.nodes` gauge shows how many nodes are alive.

You cancelled and see an error
:   Check `ApiCallDetails.IsCancelled`. See [failures and cancellation](../concepts/failures-and-cancellation.md).

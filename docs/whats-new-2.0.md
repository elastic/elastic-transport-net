---
navigation_title: What is new in 2.0
---

# What is new in 2.0

2.0 is a correctness release first. Its request pipeline is modelled as explicit states and checked against a reference model over generated clusters. That work found and fixed about twenty defects in retries, sniffing, ping, node health and cancellation. What you have to change is in [moving from 1.x to 2.0](migration-2.0.md).

## A pipeline that behaves as its documentation says

Every decision of the pipeline is drawn in [the request pipeline](concepts/request-pipeline.md), and the drawing is executed. Tests derive their expected results from the diagrams and from a reference model, over generated clusters with node failures, dead times, sniffs, pings, cancellation and concurrency, and compare them with the transport. The fixes fall in five groups.

Retries and time
:   `MaxRetries` and `MaxRetryTimeout` are enforced. An infinite `RequestTimeout` still attempts a node. A `500`, a `400` or bad credentials are reported as what they are, not as the retries or the time having run out.

Sniffing and ping
:   A failed sniff or ping of the topology no longer fails the request. Sniffing of stale clusters pauses after a failure. A sniff after a failed ping skips the node that just failed. Only one sniff per pool runs at a time. A sniff that finds more nodes grows the retry budget.

Node health
:   The state of a node is one atomic union: `Untested`, `Alive`, `Dead` or `Resurrected`. Concurrent failures count as one failed attempt. Bad credentials and a caller's cancellation take no node out of rotation. See [node health](concepts/node-health.md).

Failures that were hidden or wrong
:   A connection that breaks halfway through a body fails over like one that breaks before the headers. A node that stalls halfway through a body ends at `RequestTimeout`. A cancelled request is `PipelineFailure.Cancelled`.

Resources
:   The response of a node that failed over is disposed. An evicted handler is disposed. A handler that recycles its own connections is left alone. A `PipeReader` body is sent again on a retry when it is buffered. A shared `Uri` is filled in before it is shared. The per-request configuration cache is bounded.

## Seeing what the transport does

- A `Meter` named `Elastic.Transport` for what happens on top of one HTTP request: the duration of a request with its outcome (`success`, `cancelled` or the `PipelineFailure`), the attempts it needed, nodes taken out of rotation, nodes alive and dead, and pings and sniffs. Nothing is timed or recorded unless a listener subscribes. See [metrics](usage/metrics.md).
- `PipelineFailure.Cancelled` and `ApiCallDetails.IsCancelled` tell a caller that gave up apart from a node that failed. See [failures and cancellation](concepts/failures-and-cancellation.md).
- The audit trail records every ping, sniff and call, and the reason a request ended. See [diagnostics](usage/diagnostics.md).

## New in the response and request types

- `ErrorResponse` can be derived, so a client or product registration outside the package can return its own parsed error. See [a product registration](build-a-client/product-registration.md#report-errors).
- `JsonResponse` replaces `DynamicResponse` and the `Microsoft.CSharp` dependency, and works with trimming and native AOT. See [JsonResponse](usage/json-response.md).
- `PostData.Serializable<T>` and `PostData.MultiJson` have overloads that take a `JsonTypeInfo<T>`, so request bodies serialize without reflection. See [serialization](usage/serialization.md).

## Smaller and safer

- TCP keep-alive probes are on by default on every target, and connections per server are not limited by default.
- A stream response with the wrong `Content-Type` throws instead of returning an empty body with a `200`.
- A configuration is locked once a transport uses it, so a half-applied change cannot happen.
- Response builders return a `ValueTask`.
- The transport targets `netstandard2.0`, `net462`, `net8.0`, `net10.0` and `net11.0`, and the packages are published to nuget.org with trusted publishing.

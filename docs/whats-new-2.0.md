# What is new in 2.0

2.0 is a correctness release first. Its request pipeline was modelled as explicit states and checked against a reference model over generated clusters,
which found and fixed about twenty defects in retries, sniffing, ping, node health and cancellation. It is also cheaper per request than 1.x and
as fast as a raw `HttpClient`. What you have to change is in [moving from 1.x to 2.0](migration-2.0.md).

## Throughput: the same as a raw HttpClient

The transport adds a node pool, retries, failover, an audit trail, response parsing and metrics on top of `HttpClient`. It does that without
costing throughput. The same GET, against the same server, through each client:

| Client (a `GET` of a 2 KB JSON body, 3 nodes, `StringResponse`) | 32 in flight | 128 in flight | Allocated per request |
|---|---|---|---|
| raw `HttpClient` (`GetStringAsync`, round robin over 3 URLs) | 116,000 to 122,000 req/s | 122,000 to 125,000 req/s | 7.3 KB |
| `Elastic.Transport` 2.0 | 112,000 to 117,000 req/s | 114,000 to 117,000 req/s | 9.3 KB |
| `Elastic.Transport` 1.1.0 | 108,000 to 117,000 req/s | 111,000 to 120,000 req/s | 11.0 KB |

How to read it:

- **Throughput is bound by the loopback and the server, not by the transport.** Client and server share one machine, so the numbers are a
  ceiling that all three clients reach within the run-to-run noise (about 5%: the same client moved by that much between two runs). Do not read a
  ranking into rows that overlap. At a real network's latency the difference of a few microseconds of CPU a request does not show.
- **The transport allocates about 2 KB more than `GetStringAsync`, and 15% less than 1.x.** The 2 KB is what a transport response is: the `ApiCallDetails`,
  the audit trail (on by default, `DisableAuditTrail` turns it off), the endpoint and the response object. A `VoidResponse` call allocates about 4 KB against 2.6 KB for a raw call.
- Measured with .NET 10 on Apple silicon, Release builds, Kestrel as the server (`benchmarks/Elastic.Transport.HttpBenchmarks serve`), a 20,000 request
  warm-up, then three rounds of 8 seconds per setting; the table gives the range of the three rounds (the middle one is the median). `ThrowExceptions`
  is on and pings are off for both transports. The harness in `benchmarks/Elastic.Transport.HttpBenchmarks` runs the same thing and more (TLS, authentication,
  large bodies, kills, dumps) and is described in its README.

Allocations came down for every request, because they are paid in GC time under load:

- the per-request state (`RequestAttempt`, the node view, the `Uri` of a path on a node, the audit) is reused or folded into the state machine instead of allocated;
- response builders return a `ValueTask`, and the node list of a pool of live nodes is not copied on every request;
- `RecyclableMemoryStreamFactory` is bounded, so what a memory dump shows as pooled has a ceiling.

## A pipeline that behaves as its documentation says

Every decision of the pipeline is drawn in [the request pipeline](request-pipeline.md), and the drawing is executed: tests derive their expected
results from the diagrams and from a reference model, over generated clusters (node failures, dead times, sniffs, pings, cancellation, concurrency) and
compare them with the transport. What that fixed:

- **Retries and time:** `MaxRetries` and `MaxRetryTimeout` are enforced; an infinite `RequestTimeout` attempts a node; a 500, a 400 or bad credentials
  are reported as what they are, not as the retries or the time having run out.
- **Sniffing and ping:** a failed sniff or ping of the topology no longer fails the request; sniffing stale clusters pauses after a failure; a sniff after a
  failed ping skips the node that just failed; one sniff per pool at a time; a sniff that finds more nodes grows the retry budget.
- **Node health:** the state of a node is one atomic union (`Untested`, `Alive`, `Dead`, `Resurrected`). Concurrent failures are one failed attempt, bad credentials and a
  caller's cancellation take no node out of rotation.
- **Failures that were hidden or wrong:** a connection that breaks halfway through a body fails over like one that breaks before the headers; a node that
  stalls halfway through a body ends at `RequestTimeout`; a cancelled request is `PipelineFailure.Cancelled`.
- **Resources:** the response of a node that failed over is disposed, an evicted handler is disposed, a handler that recycles its own connections is left
  alone, a `PipeReader` body is sent again on a retry, a shared `Uri` is filled in before it is shared, and the per-request configuration cache is bounded.

## Held up under a soak

A soak run (`benchmarks/Elastic.Transport.HttpBenchmarks/soak.sh`) puts the transport in front of one server process per node, kills nodes on a
schedule, resets connections, cancels some of the calls and takes heap dumps and traces at intervals. One hour at 64 concurrent workers made 152 million calls with none
answered wrongly, a flat p99, and no library type that grows in the heap dumps; nodes cycled between dead and alive within seconds of a kill and a restart. The transport is
under 1% of the CPU samples of the trace; the rest is `HttpClient`, the socket and the serializer.

## Seeing what the transport does

- A `Meter` named `Elastic.Transport` for what sits above one HTTP request: the duration of a request with its outcome (`success`, `cancelled`, or the `PipelineFailure`),
  the attempts it needed, nodes taken out of rotation, nodes alive and dead, pings and sniffs. Nothing is timed or recorded unless a listener subscribes. See [metrics](metrics.md).
- `PipelineFailure.Cancelled` and `ApiCallDetails.IsCancelled`: a caller that gave up is told apart from a node that failed.
- The audit trail records every ping, sniff, call and the reason a request ended.

## Smaller and safer

- `JsonResponse` replaces `DynamicResponse` and the `Microsoft.CSharp` dependency, and works with trimming and native AOT. See [response types](response-types.md).
- TCP keep-alive probes are on by default on every target, and connections per server are not limited by default.
- A stream response that gets the wrong `Content-Type` throws instead of returning an empty body with a `200`.
- A configuration is locked once a transport uses it, so a half-applied change cannot happen.
- Targets `netstandard2.0`, `net462`, `net8.0`, `net10.0` and `net11.0`; the packages are published to nuget.org with trusted publishing.

---
navigation_title: Failures and cancellation
---

# Failures and cancellation

A request can fail in many ways: no node answers, the answer is an error, the time runs out, or you cancel. The transport reports each as a `PipelineFailure`, and it gives you a choice of how to receive it: as a response or as an exception.

## Two ways to receive a failure

By default the transport does not throw for a failed request. It returns a response, and the response says what went wrong.

```csharp
var response = await transport.GetAsync<StringResponse>("/my-index/_search");

if (!response.ApiCallDetails.HasSuccessfulStatusCode)
{
    Console.WriteLine(response.ApiCallDetails.HttpStatusCode);       // null when no node answered
    Console.WriteLine(response.ApiCallDetails.OriginalException);    // for example an HttpRequestException
    Console.WriteLine(response.ApiCallDetails.DebugInformation);     // the audit trail, as text
}
```

When you set `ThrowExceptions`, the same failure becomes a `TransportException`. Its `FailureReason` is the `PipelineFailure`, and its `ApiCallDetails` and `AuditTrail` are the same as in the response.

```csharp
var settings = new TransportConfigurationDescriptor(new Uri("http://localhost:9200"))
    .ThrowExceptions();

try
{
    await new DistributedTransport(settings).GetAsync<StringResponse>("/");
}
catch (TransportException e) when (e.FailureReason == PipelineFailure.BadRequest)
{
    Console.WriteLine(e.DebugInformation);
}
```

`ThrowExceptions` changes how a failure is delivered, and nothing else: the transport makes the same attempts either way. You can also set it on one request. See [configuration](../usage/configuration.md).

::::{note}
A JSON body that cannot be parsed into a `JsonResponse` is an unexpected error, not a pipeline failure. It throws an `UnexpectedTransportException` even when `ThrowExceptions` is off.
::::

## The failure reasons

| `PipelineFailure` | Meaning |
|---|---|
| `BadAuthentication` | The node answered `401`. No other node is tried, because the credentials would fail on all of them. |
| `BadResponse` | The node answered, and the answer was not acceptable and not a known error. |
| `BadRequest` | The request failed before an answer arrived: a refused connection, a reset, or the request timeout. |
| `PingFailure` | A ping failed. |
| `SniffFailure` | A sniff failed. |
| `CouldNotStartSniffOnStartup` | The first sniff failed, so the request could not start. |
| `MaxRetriesReached` | The attempts reached `MaxRetries`. |
| `MaxTimeoutReached` | The elapsed time reached `MaxRetryTimeout`. |
| `NoNodesAttempted` | Every node was filtered out. A too strict `NodePredicate` causes this. |
| `Cancelled` | You cancelled the request through its `CancellationToken`. |
| `Unexpected` | An exception that the pipeline could not classify. |

## What is a failure and what is an answer

The transport separates *a node that cannot serve* from *a node that answered no*.

- A `502`, `503` or `504`, a refused connection, a reset connection and an unexpected content type mean that the node cannot serve. The transport tries the next node.
- A `400`, a `404` or a `500` is an answer. The node understood the request and decided. Another node would give the same answer, so the transport returns it to you as it is.
- A `401` is an answer about your credentials. The node stays in rotation and the transport does not try another node.

A `404` for `GET /my-index/_doc/1` is a normal result, and your code reads `ApiCallDetails.HttpStatusCode`. The product registration decides which status codes count as success. See [a product registration](../build-a-client/product-registration.md).

## Time and attempts

Three settings limit a request, and they limit different things.

| Setting | Limits | Default |
|---|---|---|
| `RequestTimeout` | One HTTP attempt, from the send to the last byte of the body | 10 minutes |
| `PingTimeout` | One ping | 2 seconds, 5 seconds over TLS |
| `MaxRetryTimeout` | The whole call, with all its attempts | the value of `RequestTimeout` |
| `MaximumRetries` | The number of nodes tried after the first | every node in the pool |

A node that sends the headers and then stalls in the body ends at `RequestTimeout`. The transport treats that like a node that does not answer, and it tries the next node.

Choose `RequestTimeout` for the slowest legitimate request, such as a large search. Choose `MaxRetryTimeout` for the longest that your caller can wait.

## Cancellation

Pass a `CancellationToken` to any `...Async` call. When you cancel it, the request ends as `PipelineFailure.Cancelled`.

```csharp
using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

var response = await transport.GetAsync<StringResponse>("/my-index/_search", cts.Token);

if (response.ApiCallDetails.IsCancelled)
    Console.WriteLine("The caller gave up.");
```

Cancellation is a decision of your token, and of nothing else.

- `ApiCallDetails.IsCancelled` is `true`, and with `ThrowExceptions` the `TransportException` has `FailureReason` `Cancelled`.
- A request that ran out of time is `BadRequest` or `MaxTimeoutReached`, never `Cancelled`, even when you made the timeout with a token of your own.
- A cancellation does not mark a node dead. A caller that goes away says nothing about the node it was waiting for.
- When the node already answered with a known error, such as a `404`, before the transport saw your cancellation, that answer is the result.
- The metrics outcome of a cancelled request is `cancelled`. See [metrics](../usage/metrics.md).

::::{tip}
Tell a cancellation apart from a failure in your own error handling and in your alerts. A cancelled request is normal when a user closes a page, and it is not evidence of a sick cluster.
::::

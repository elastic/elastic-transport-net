# Moving from 1.x to 2.0

Elastic.Transport 2.0 fixes a set of defects in how a request walks its nodes, and tightens a few public types that
should never have been mutable. If you only use `ITransport`, `TransportConfiguration` and the node pools, most of this
will not touch you, but the behaviour fixes can change results, so read that section.

## Upgrade checklist

Most applications that go through `DistributedTransport` and a client built on it only need to recompile. Check these, in this order:

| If your code ... | Then |
|---|---|
| uses `DynamicResponse` or `ElasticsearchDynamicResponse` | move to `JsonResponse` ([table](#dynamicresponse-is-removed-use-jsonresponse)) |
| switches over every `PipelineFailure`, or treats a cancelled request as `BadRequest` | add a `Cancelled` case, or check `ApiCallDetails.IsCancelled` first |
| reads `ApiCallDetails` of a `StreamResponse` or `PipeResponse` and expects an empty `200` for another `Content-Type` | handle the `TransportException` (`BadResponse`), or send `Accept: */*` |
| changes a `TransportConfigurationDescriptor` after creating a transport | finish configuring first, or copy it with `new TransportConfigurationDescriptor(configuration)` |
| uses `ITransportConfiguration.PipelineProvider`, `RequestPipeline`, `RequestPipelineFactory`, `SemVersion` or `VersionInfo` | they are internal now; there is no replacement, none was a usable extension point |
| implements `ResponseFactory` or builds responses itself | the factory methods return a `ValueTask` ([below](#response-builders-return-a-valuetask)) |
| relies on a request trying every node whatever `MaxRetries` says | set `MaxRetries` to what you mean |
| used `AfterSucceeds` or `ThrowsAfterSucceeds` in a `VirtualizedCluster` test | they are removed from the rules (#268) |
| relied on `ConnectionLimit` being 80 by default | set `ConnectionLimit(80)`: the default is now no limit ([below](#the-connection-limit-is-no-longer-80)) |
| implements `ITransportConfiguration` yourself | add `OnNodeStateChanged`, a new member of the interface ([below](#new-members-on-public-types)) |
| derives from `StreamResponseBase` | it is `IAsyncDisposable` now: dispose it with `await using` ([below](#new-members-on-public-types)) |
| runs behind a proxy or a load balancer that cuts idle connections | nothing to do: TCP keep-alive is on by default, tune `KeepAliveTime` and `KeepAliveInterval` if needed |

Run your tests with a listener on the `Elastic.Transport` meter ([metrics](usage/metrics.md)) for a day: `elastic.transport.node.dead` and the `outcome` of
`elastic.transport.request.duration` show a pool that is losing nodes, or a failure that used to hide as a retry. What the release gives you in return is in [what is new in 2.0](whats-new-2.0.md).

## Behaviour changes

- **`MaxRetries` is enforced.** A request used to try every node in the pool whatever `MaxRetries` said. A request now
  makes at most `min(MaxRetries, nodes - 1) + 1` attempts.
- **Request-level settings win.** `UserAgent`, `ForceNode`, `DisableSniff`, `EnableHttpCompression`, `MaxRetries` and
  `DisablePings` set on a single request now override the transport's value. Before, the transport's value won for the
  first four, and the request's value was ignored for the last two. A transport-level `ContentType` is also honoured.
- **`MaxRetryTimeout` is honoured.** It was accepted and ignored. It now bounds the whole request including retries,
  and defaults to `RequestTimeout` as documented.
- **Bad credentials on a ping stop the request.** A 401 on a ping was rethrown as a recoverable ping failure, so every
  node was pinged in turn until retries ran out. It now surfaces as `PipelineFailure.BadAuthentication`, as documented.
- **A request cancelled by its caller is `PipelineFailure.Cancelled`.** It used to be reported as `BadRequest` (or whatever
  the node it was waiting for had failed with), which is also what a timeout looks like. `TransportException.FailureReason`
  is now `Cancelled`, and the new `ApiCallDetails.IsCancelled` is `true`, whether or not `ThrowExceptions` is set (it still
  wraps: an `OperationCanceledException` is not thrown). `PipelineException.Recoverable` is `false` for it. Code that
  switches on `PipelineFailure` over every value needs a `Cancelled` case, and code that treated a cancel as `BadRequest`
  should check `IsCancelled` first. A timeout is still `BadRequest` or `MaxTimeoutReached`.
- **A connection that breaks while the response body is read fails the call** as it does before the headers: `ThrowExceptions` says
  whether it throws, the next node is tried, and the node leaves rotation. It used to escape as an `UnexpectedTransportException`
  with `ThrowExceptions` off, without failover.
- **`RequestTimeout` covers reading the body.** It used to end when the headers arrived, so a node that stalled halfway through a body held the
  call for ever. The body is read for the time that is left of `RequestTimeout`.
- **Requests that fail together on a node are one failed attempt.** Sixty-four requests in flight to a node that dies used to add sixty-four failed
  attempts, and the dead time doubles every two of them (up to `MaxDeadTimeout`), so a node that came back stayed out for up to 30 minutes.
  A failure on a node that is already dead changes nothing.
- **A request cancelled by its caller leaves every node in rotation.** It used to mark the node it was waiting for dead.
- **Sniffing tries every node.** It used to give up after the first node that failed.
- **Stale-cluster sniffing can fire.** `NodePool.LastUpdate` starts at the pool's creation time instead of `null`.
- **Error bodies.** `ApiCallDetails.ResponseBodyInBytes` holds the body of every non-success response, including HTML
  from a proxy, even when `SkipDeserializationForStatusCodes` applies. (This was already the behaviour of 1.x; the old
  7.x tests asserted otherwise.)

- **Connection pools are keyed on what a handler is built from.** Two requests share an HTTP handler (and so a connection
  pool) exactly when their compression, proxy, DNS refresh, certificates and transport settings are the same. Before,
  the key was a hash that could collide across different proxy credentials, ignored several of those settings, and
  included `RequestTimeout`, so each distinct per-request timeout opened its own pool.
- **Byte-array bodies are not copied when nothing transforms them** (`PostData.Bytes` with request compression off).
- **Pooled streams come from `Microsoft.IO.RecyclableMemoryStream`.** `RecyclableMemoryStreamFactory` is unchanged, but its
  ETW event source is now the package's (`Microsoft-IO-RecyclableMemoryStream`) and the package depends on `System.Memory`
  below net8.0. The default `MemoryStreamFactory` is still a plain `MemoryStream`, on purpose: a pool keeps memory for reuse,
  which a memory dump of a healthy application then shows, and people read that as a leak. Pooling is opt-in
  (`MemoryStreamFactory = new RecyclableMemoryStreamFactory(blockSize: 16 * 1024)`), and worth it for large bodies that are
  serialized and not compressed. With compression on, the default, the two are about equal.
  `RecyclableMemoryStreamFactory` is now **bounded**: by default it keeps at most 50 MB idle
  (`RecyclableMemoryStreamFactory.DefaultMaximumFreeBytes`), and buffers returned beyond that are left to the garbage
  collector, so what a memory dump shows as pooled has a ceiling. Before, the pool kept its high-water mark forever. Choose
  your own with `new RecyclableMemoryStreamFactory(blockSize, maximumFreeBytes)`. Memory held by streams that are in use is
  not counted. Pooling pays off for large bodies and costs for small ones, because a short-lived small allocation is cheap and the pool's own overhead is not.

## API changes

- `ApiCallDetails.ResponseMimeType` is gone. It was obsolete and only forwarded to `ResponseContentType`: read `ApiCallDetails.ResponseContentType` instead.
- `Node.IsResurrected` is read-only. The pool is the only thing that decides a node is due a ping.
- `Node` health is exposed through `IsAlive`, `IsResurrected`, `DeadUntil` and `FailedAttempts` as before, but they are
  now read from one atomic state, so you can no longer observe a half-updated node.
- `RequestPipeline` and `RequestPipelineFactory` are internal, and so is `RequestAttempt`. They were never a usable
  extension point (the factory's constructor was already internal), and nothing in this organisation's repositories
  referenced them. `ITransportConfiguration.PipelineProvider` and `TransportConfigurationDescriptor.PipelineProvider()`
  are gone with them.
- `Elastic.Transport.VirtualizedCluster`: `ExposingPipelineFactory<T>` is internal. It existed to hand out a
  `RequestPipeline` from the test-support package, and was the only public way to obtain one; it never registered itself
  with the transport, so it had no effect on how requests ran.
- `RuleOption<TFirst, TSecond>` (VirtualizedCluster) is a C# 15 union, so an absent option is `RuleOption<...>?` rather than
  `null`. Rules still read `Fails(Times(2), 503)` and `FailAlways(new Exception())`.
- `Audit` is a record.
- `SemVersion` and `VersionInfo` are internal. They were a vendored semver parser and the base of the version objects in the client
  meta header; nothing in the Elastic .NET repositories derives `VersionInfo` or uses `SemVersion`. `ReflectionVersionInfo` stays
  public with the same members (`Major`, `Minor`, `Patch`, `Prerelease`, `Metadata`, `IsPrerelease`, `ToMetadataHeaderValue()`,
  `ToString()`, `Create<T>()`, `Create(Type)`, `TransportVersion`) but no longer derives from `VersionInfo`, because
  `elastic-ingest-dotnet` exposes one. The constructors of `DefaultMetaHeaderProvider`, `DefaultMetaHeaderProducer` and
  `MetaDataHeader` that took a `VersionInfo` are internal; the ones taking a `Type` are unchanged.
- Fixed before it went internal: `SemVersion.CompareByPrecedence` and `CompareTo`. Precedence used to end by comparing the pre-release with the
  other version's build metadata, so two equal pre-release versions compared as different. Precedence now ignores build
  metadata (semver 2.0), and `CompareTo` uses it only to break a tie, so it is zero exactly when `Equals` is true.
- `SniffingNodePool` no longer overrides `CreateView` (it held a lock around a lazy iterator, which guarded nothing).
- `netstandard2.1` stays a target, with the same public and protected API as in 1.x.
- `Elastic.Transport.VirtualizedCluster`: `SingleNodeConnection()` works, `ClientThrows()` applies per request, and a
  sniff rule without a new cluster state no longer throws.

## The connection limit is no longer 80

`TransportConfiguration.DefaultConnectionLimit` was 80 in 1.x, and is `int.MaxValue` in 2.0: a transport opens as many connections to a server as the number of requests in flight asks for. A cap at 80 hid itself as
requests waiting for a free connection, which is indistinguishable from a node that does not answer, and it cost throughput under load. If your application
depended on the cap to protect a server, set it again:

```csharp
var settings = new TransportConfigurationDescriptor(pool).ConnectionLimit(80);
```

Watch the number of connections to a node after the upgrade if your load is bursty, because the pool now grows to meet it.

## New members on public types

These do not change what existing code does, but they matter to code that implements or derives from the type:

- `ITransportConfiguration.OnNodeStateChanged` is a new member of the interface (`TransportConfiguration` and `TransportConfigurationDescriptor` implement it).
  A class of your own that implements the interface must add it, returning `null` when it has no callback. See [follow node health](usage/diagnostics.md).
- `StreamResponseBase` implements `IAsyncDisposable` as `PipeResponseBase` already did. A response that derives from it inherits `DisposeAsync`, and a
  class that declared its own `DisposeAsync` needs `new` or an `override`.
- `HttpRequestInvoker` has a constructor that takes a `Func<BoundConfiguration, HttpMessageHandler>`, to build the handler yourself
  (see [using an `HttpClient`](usage/http-client.md)).
- Two packages are new: `Elastic.Transport.Extensions.DependencyInjection` and `Elastic.Transport.Extensions.Http`
  ([dependency injection](usage/dependency-injection.md)). The `Elastic.Transport` package does not depend on either.
- The `Elastic.Transport` meter has a counter, `elastic.transport.node.recovered` ([metrics](usage/metrics.md)).

## Building

The repository pins the .NET 11 SDK (`global.json`) and builds the libraries for `netstandard2.0`, `net462`, `net8.0`,
`net10.0` and `net11.0`. C# 15 `union` types are used internally; a small internal polyfill supplies the two runtime
types below `net11.0`, so they do not appear in the public API.

## A stream response with the wrong content type throws

`StreamResponse`, `PipeResponse` and the Elasticsearch variants used to return an empty `Stream.Null` body, with a `200` status, when the server answered with another `Content-Type` than the request's `Accept`. They now throw a `TransportException` (`PipelineFailure.BadResponse`) that names both types, for a successful status code only. An error status (for example an HTML `502` from a proxy) is reported through `ApiCallDetails` as before, and typed responses such as `StringResponse` keep reporting a mismatch through `ApiCallDetails.HasExpectedContentType`.

To take whatever the server sends, set the request's `Accept` to `*/*`. That skips the content-type check for the request.

## TCP keep-alive is on by default

Connections send TCP keep-alive probes after 5 minutes of silence, then every second, and drop the connection after 5 unanswered probes. `KeepAliveTime` and `KeepAliveInterval` now default to 5 minutes and 1 second on every target (they were 2 seconds each, and only reached .NET Framework). On .NET, the transport connects the socket for `SocketsHttpHandler` through a `ConnectCallback` to set them. A deployment that wants other values sets `KeepAliveTime` and `KeepAliveInterval` on the transport configuration; the probe count is fixed at 5.

## A configuration is locked once a transport uses it

A `TransportConfigurationDescriptor` (or a subclass built on `TransportConfigurationDescriptorBase<T>`) can no longer be changed after a transport is created from it. The descriptor methods throw an `InvalidOperationException`. Before, such a change was half applied: the transport had copied its own settings, while a request with its own configuration read the live values. Finish configuring before you create the transport, or create a copy with `new TransportConfigurationDescriptor(configuration)` and change that. Two transports can still share one configuration, and the `TransportConfiguration` record is unaffected: it was already immutable and copies with `with`.

## DynamicResponse is removed: use JsonResponse

`DynamicResponse`, `ElasticsearchDynamicResponse`, `DynamicDictionary` and `DynamicValue` are gone, and with them the `Microsoft.CSharp` dependency of the package. `JsonResponse` does the same with `System.Text.Json`'s own DOM, reads the same paths, and needs no runtime binder, so it works with native AOT and trimming without exceptions. See [response types](usage/response-types.md).

| Was | Is |
|---|---|
| `transport.Get<DynamicResponse>(path)` | `transport.Get<JsonResponse>(path)` |
| `transport.Get<ElasticsearchDynamicResponse>(path)` | `transport.Get<ElasticsearchJsonResponse>(path)` |
| `response.Body.Get<int>("a.b")` | `response.Get<int>("a.b")` |
| `response.Body.a.b` (the `dynamic` keyword) | `response.Body["a"]["b"]`, or `response.Get<T>("a.b")` |
| `response.Body.Get<DynamicDictionary>("a")` | `response.Get<JsonNode>("a")` |

The paths are the ones of `DynamicResponse.Get<T>(path)` as it read them after #269: `[N]`, `_first_`, `_last_`, `[first()]`, `[last()]`, `_arbitrary_key_` and `\.` for a dot in a key. Two things to look for when you move: a path that leads nowhere reads as the default of the type (as it did), and an object or an array reads as a `JsonNode`, not as a `string`.

## Response builders return a ValueTask

`ResponseFactory.CreateAsync`, `IResponseBuilder.BuildAsync` and the `BuildAsync` of `TypedResponseBuilder<TResponse>` return a `ValueTask<TResponse>` instead of a `Task<TResponse>`. Most response types are built without waiting for anything, and a `Task` for each of them was an allocation per request. `await` works as before. A custom response builder or response factory changes its return type: `Task.FromResult(x)` becomes `new ValueTask<T>(x)`, and an `async Task<T>` method becomes `async ValueTask<T>`. A caller that needs a `Task` calls `.AsTask()`.

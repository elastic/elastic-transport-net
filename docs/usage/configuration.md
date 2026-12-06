---
navigation_title: Configuration
---

# Configuration

You configure the transport at two levels. The *transport configuration* applies to every request. A *request configuration* applies to one request and wins over the transport configuration.

## The transport configuration

`TransportConfiguration` is a set of properties that you set when you create it. `TransportConfigurationDescriptor` is the fluent form of the same settings. Both produce an `ITransportConfiguration`.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .Authentication(new ApiKey("<api key>"))
    .RequestTimeout(TimeSpan.FromSeconds(30))
    .MaximumRetries(2)
    .GlobalHeaders(new System.Collections.Specialized.NameValueCollection { { "X-App", "orders" } });

var transport = new DistributedTransport(settings);
```

A configuration is locked once a transport uses it. Create a new configuration for a different transport.

The `<api key>` is a placeholder. Read the real one from user secrets or an environment variable, not from source code. [Dependency injection and logging](dependency-injection.md#keep-api-keys-out-of-the-file) shows how.

## Settings by purpose

::::{dropdown} Timeouts and retries
| Setting | Effect | Default |
|---|---|---|
| `RequestTimeout` | The longest one HTTP attempt can take, including reading the body | 10 minutes |
| `PingTimeout` | The longest a ping can take | 2 seconds, 5 over TLS |
| `MaxRetryTimeout` | The longest the whole call can take, all attempts included | `RequestTimeout` |
| `MaximumRetries` | How many nodes to try after the first | every node in the pool |
| `DeadTimeout`, `MaxDeadTimeout` | The start and the limit of the [dead node back-off](../concepts/node-health.md) | about 1.5 minutes, 30 minutes |
::::

::::{dropdown} Discovery
| Setting | Effect | Default |
|---|---|---|
| `SniffOnStartup` | Sniff before the first request | on, for pools that can sniff |
| `SniffOnConnectionFault` | Sniff after a node fails | on, for pools that can sniff |
| `SniffLifeSpan` | Sniff again when the cluster information is older than this | 1 hour |
| `DisablePing` | Never ping a node before a call | off |
| `NodePredicate` | Leave nodes out of your calls | none |
::::

::::{dropdown} Authentication and TLS
| Setting | Effect |
|---|---|
| `Authentication` | `ApiKey`, `Base64ApiKey` or `BasicAuthentication`. A `CloudNodePool` sets this for you. |
| `CertificateFingerprint` | Trust a server certificate by its SHA-256 fingerprint |
| `ServerCertificateValidationCallback` | Your own certificate validation |
| `ClientCertificate`, `ClientCertificates` | A certificate that the client presents |
::::

::::{dropdown} Headers and metadata
| Setting | Effect |
|---|---|
| `GlobalHeaders` | Headers on every request |
| `GlobalQueryStringParameters` | Query string parameters on every request |
| `UserAgent` | The `User-Agent` header |
| `DisableMetaHeader` | Turn off the product's client meta header |
::::

::::{dropdown} Connections and bodies
| Setting | Effect | Default |
|---|---|---|
| `ConnectionLimit` | The most connections to one server | no limit |
| `EnableHttpCompression` | Compress request bodies with gzip, and accept compressed responses | on |
| `EnableTcpKeepAlive` | TCP keep-alive probe timing | on |
| `Proxy` | Send requests through a proxy | none set |
| `DisableAutomaticProxyDetection` | Do not look up the system proxy automatically | off |
| `DnsRefreshTimeout` | How long a connection can live before it re-resolves DNS | 5 minutes |
| `DisableDirectStreaming` | Buffer request and response bytes so you can read them afterwards | off |
::::

::::{dropdown} Diagnostics
| Setting | Effect |
|---|---|
| `ThrowExceptions` | Throw a `TransportException` for a failed request |
| `DisableAuditTrail` | Do not record the audit trail |
| `EnableDebugMode` | Keep the request and response bytes and the audit trail, and call a callback when a request completes |
| `OnRequestCompleted` | Call a function with the `ApiCallDetails` of every request |
| `OnNodeStateChanged` | Call a function when a node leaves the rotation or comes back to it |
::::

## One request, different settings

Pass an `IRequestConfiguration` to a call. `RequestConfiguration` is the immutable form, and `RequestConfigurationDescriptor` is the fluent one. A value you set on the request wins. A value you leave unset falls back to the transport.

```csharp
var response = await transport.RequestAsync<StringResponse>(
    HttpMethod.GET,
    "/my-index/_search",
    postData: null,
    localConfiguration: new RequestConfiguration
    {
        RequestTimeout = TimeSpan.FromSeconds(5),
        MaxRetries = 0,
        ThrowExceptions = true,
        OpaqueId = "nightly-report-42",
    }
);
```

Useful per-request settings:

`OpaqueId`
:   A label that Elasticsearch writes to its logs and tasks API for this request.

`ForceNode`
:   Send the request to this node, and to no other.

`AllowedStatusCodes`
:   Status codes that count as a valid response for this call.

`ResponseBuilders`
:   Build the response with your own `IResponseBuilder`. See [reading responses](reading-responses.md).

Keep and reuse a `RequestConfiguration` that you send often. The transport remembers the bound result of the last few configurations it saw.

The connection settings are described in [HTTP client and connections](http-client.md).

## Replace a component

The transport takes these components in its constructor, and you can supply your own:

`IRequestInvoker`
:   Sends one HTTP request. The default is `HttpRequestInvoker`, built on `HttpClient`. `InMemoryRequestInvoker` returns canned responses for tests.

`Serializer`
:   Turns objects into bytes and back. See [serialization](serialization.md).

`NodePool`
:   Holds the nodes. See [node pools](../concepts/node-pools.md).

`ProductRegistration`
:   Teaches the transport the rules of one product. See [a product registration](../build-a-client/product-registration.md).

```csharp
var transport = new DistributedTransport(
    new TransportConfiguration(
        pool,
        requestInvoker: new HttpRequestInvoker(),
        serializer: new MySerializer(),
        productRegistration: ElasticsearchProductRegistration.Default
    )
);
```

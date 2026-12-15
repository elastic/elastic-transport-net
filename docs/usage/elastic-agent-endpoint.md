---
navigation_title: Elastic Agent HTTP endpoint
---

# Send to the Elastic Agent HTTP endpoint

The [Custom HTTP Endpoint Logs integration](https://www.elastic.co/docs/reference/integrations/http_endpoint) of Elastic Agent (the `http_endpoint` input of Filebeat) listens on a port and turns what it receives into documents. The transport talks to it with the default product registration: the agent is one node, it has no ping and no sniffing, and any `2xx` answer is a success. This page says what to configure and what the agent answers.

For events that arrive one after the other, use the [`ElasticAgentChannel`](https://elastic.github.io/elastic-ingest-dotnet/) of `Elastic.Ingest.Transport`, which buffers, batches, retries and signs on top of what is described here.

The answers below were measured against Filebeat 9.5.7, which runs the same input: `200`, `400`, `401`, `405`, `406`, `415` and `504`, gzip, newline separated objects, and what the signature covers. `413` and `503` are from the documentation and were not tried. Check the behaviour when you move to another version.

## Configure the transport

```csharp
var transport = new DistributedTransport(
    new TransportConfigurationDescriptor(new SingleNodePool(new Uri("http://agent:8080")))
        .DisablePing()
        .GlobalHeaders(new NameValueCollection { ["X-Secret"] = "<secret.value>" })); // <1>

var response = await transport.PostAsync<StringResponse>(
    "/ingest?wait_for_completion_timeout=30s", // <2>
    PostData.String("""[{"message":"one"},{"message":"two"}]"""));
```

1. The `secret.header` and `secret.value` settings of the integration. For basic authentication, use `.Authentication(new BasicAuthentication("user", "password"))`.
2. `url` is the path of the integration (`/` by default), and the port is `listen_port`.

## What to send

- **A JSON object, or an array of objects, in each request.** Each object becomes one document. The documentation lists nothing else. The agent also reads several objects separated by newlines (two lines gave two documents), but do not rely on it.
- **`Content-Type: application/json`.** The transport sends it for a `PostData` of a string or bytes, and the agent answers `415` to another type, `application/x-ndjson` included, unless the `content_type` of the integration says otherwise.
- **`POST`**, or the `method` of the integration (`PUT` and `PATCH` are offered). Any other method answers `405`.
- **Gzip when you like.** `EnableHttpCompression` compresses the request and adds `Content-Encoding: gzip`. The documentation says any other `Content-Encoding` answers `415`.
- **No other query than `wait_for_completion_timeout`.** A different query answers `400`.

## What the agent answers

| Status | Meaning | What to do |
|---|---|---|
| `200` | The body was read and queued. The body of the answer is the `response_body` of the integration, `{"message": "success"}` by default. | Done. See below for what it guarantees. |
| `400` | The body is not JSON, or the query is not accepted. | Fix the request: the same one fails again. |
| `401` | The secret, the password or the HMAC signature is wrong. | Fix the credentials. |
| `405`, `406`, `415` | A wrong method, no body, or a wrong content type. | Fix the request. |
| `413` | The body is larger than the agent takes (25 MiB when it checks an HMAC signature without `max_body_bytes`). | Send less per request. |
| `503` | The agent holds too many bytes (`max_in_flight_bytes`, `high_water_in_flight_bytes`) and sends a `Retry-After` header. | Retry later. The transport retries it, but does not read `Retry-After`. |
| `504` | With `wait_for_completion_timeout`: the agent could not publish in time. | Retry: the event may be published twice. |
| no status | The connection failed. | Retry. |

The transport reports each of these as a response with `ApiCallDetails`. It treats `502`, `503` and `504` as failures to retry, but with one node it makes one attempt (the probe behind this page saw one attempt for a `504` and for a refused connection): retry the request yourself, or use the channel.

### What a `200` means

Without `wait_for_completion_timeout`, a `200` says that the agent read the body. It may lose the event before it reaches the output, when the agent stops. With `?wait_for_completion_timeout=30s`, the agent answers when the event is published to its output, and `504` when it is not in time. Publishing waits for the flush of the queue of the agent: about 9 seconds in a Filebeat with the default queue settings. Give the request a timeout that is longer than the wait.

## Sign the request

When the integration checks an HMAC signature (`hmac.header`, `hmac.key`), the agent computes it over the bytes of the request **as it receives them**. A body sent with `Content-Encoding: gzip` is signed compressed: a signature over the plain text answers `401`. The transport cannot sign for you, because the signature depends on the body. Compress the body yourself, sign those bytes, and send the signature and `Content-Encoding: gzip` as headers of the request:

```csharp
var compressed = Gzip(json);
var signature = "sha256=" + Convert.ToHexString(HMACSHA256.HashData(key, compressed)).ToLowerInvariant();
var request = new RequestConfiguration
{
    ContentType = "application/json",
    EnableHttpCompression = false, // the body is compressed already
    Headers = new NameValueCollection { ["Content-Encoding"] = "gzip", ["X-Sig"] = signature }
};
await transport.RequestAsync<StringResponse>(new EndpointPath(HttpMethod.POST, "/ingest"), PostData.Bytes(compressed), null, request);
```

Sending a `Content-Encoding` header of your own needs `Elastic.Transport` 2.1.1 or later. Earlier versions drop it.

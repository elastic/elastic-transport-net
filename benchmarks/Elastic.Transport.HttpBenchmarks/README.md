# Elastic.Transport.HttpBenchmarks

Throughput, latency and allocation of the transport over **real HTTP**, against a server whose nodes are the nodes of a `VirtualizedCluster`.

- `serve` starts a Kestrel server on `127.0.0.1:19200` and up (one port per node). A request that arrives on a node's port is replayed into the
  virtual cluster as a call to that node, and the response the cluster builds is written back. What a node does is a rule of the cluster, as in the tests.
- `load` (the default) drives the transport against it, case after case and at several concurrencies, next to a raw `HttpClient` doing the same work.
  The difference between a transport case and its baseline is what the transport costs.

```bash
# terminal 1: the server (NODES, SCENARIO=healthy|flaky, BODY bytes, DELAY_MS)
dotnet run -c Release -f net11.0 --project benchmarks/Elastic.Transport.HttpBenchmarks -- serve

# terminal 2: the load (CONC, SECONDS, ONLY=<part of a case name>, ALLOCS=1, PROXY=1, NODES)
CONC=1,8,32,128,512 SECONDS=5 dotnet run -c Release -f net11.0 --project benchmarks/Elastic.Transport.HttpBenchmarks
```

| Variable | Meaning |
|---|---|
| `NODES` | Nodes (ports) of the server, and nodes the client uses. Default 3. |
| `SCENARIO` | `healthy`, or `flaky` (the second node answers 503 to everything). |
| `BODY` | Size of the response body in bytes. Default 2000. |
| `DELAY_MS` | A delay in the server per request: with it, throughput at N workers is about N / delay until the machine saturates. |
| `CONC` | Concurrent workers per line, comma separated. |
| `ONLY` | Run only the cases whose name contains this. |
| `ALLOCS=1` | Print what the process allocated by type, sampled from the runtime's allocation ticks. |
| `PROXY=1` | Resolve the system proxy, as `HttpClient` does by default. Off here, see below. |

Columns: requests per second, p50 and p99 latency, bytes allocated per request (the whole client process), CPU of the client process as a share of
the machine, garbage collections (gen 0/1/2), and failed requests.

## Read the numbers with care

- **The client and the server share the machine.** At about 130-140k requests per second raw `HttpClient` saturates too, so at high concurrency the
  limit is the server and the operating system, and the transport shows as allocation and CPU per request, not as requests per second.
- **The system proxy is off by default.** Resolving it per request is about a fifth of the busy CPU on macOS (`CFNetworkCopyProxiesForURL`), for the
  transport and the baseline alike. Turn it on with `PROXY=1` to see it.
- **Allocation by type is a sample**, one tick about every 100 KB. With a few KB per request, treat it as a guide and confirm a change with the
  bytes-per-request column, or with a micro-benchmark of the one call.
- **A port is a port.** The server uses 19200 and up so that it does not collide with a real Elasticsearch, or with a test that expects nothing on 9200.

## Profiling the client

`dotnet-trace` (the sampled thread time profile) over a single case, long enough to collect samples:

```bash
ONLY="transport GET VoidResponse" CONC=32 SECONDS=45 \
  dotnet-trace collect --profile dotnet-sampled-thread-time --output prof.nettrace -- \
  dotnet path/to/Elastic.Transport.HttpBenchmarks.dll
dotnet-trace convert prof.nettrace --format speedscope --output prof
```

Most of the sampled thread time is parked thread-pool workers and the socket event loop. Drop the stacks that contain `LowLevelLifoSemaphore`,
`WaitOneNoCheck` or `WaitForSocketEvents` before attributing anything, then read the rest by leaf frame and by the assembly it belongs to.

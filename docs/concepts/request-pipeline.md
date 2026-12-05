---
navigation_title: The request pipeline
---

# The request pipeline

The request pipeline is the code that turns one call into one or more HTTP requests. This page explains it in three zoom levels. First you see the whole request, then one node, then the detail flows for ping, sniff and bad responses. Every box in the diagrams is a type, an enum value or a method in the code, and tests check the behaviour against the diagrams.

::::{tip}
Read the first two diagrams and the worked example. The detail flows are reference material that you can return to when an audit trail surprises you.
::::

## Level 1: one request

`DistributedTransport.RequestAsync` binds the configuration, makes sure the pool had its first sniff if it should, and then offers nodes one at a time until one succeeds or the budget is spent.

```mermaid
flowchart TD
    start([Request]) --> bind["Bind configuration<br/>request-level values win over transport-level ones"]
    bind --> first{"Pool needs its<br/>first sniff?"}
    first -- yes --> sniffStart["Sniff all nodes (SniffsOnStartup)"]
    first -- no --> single
    sniffStart --> single{"Single node,<br/>no ping, no reseed?"}
    single -- yes --> one["CallSingleNodeAsync<br/>retry once if a pooled connection was already closed"]
    single -- no --> next{"NextNode:<br/>budget left?"}
    next -- "no: attempts >= MaxRetries + 1<br/>or elapsed >= 98% of MaxRetryTimeout" --> finish
    next -- yes --> node["Next node from the pool view<br/>(alive, or dead and due for a retry)"]
    node --> try["TryNodeAsync"]
    try --> outcome{"NodeOutcome"}
    outcome -- Succeeded --> finish
    outcome -- Stop --> finish
    outcome -- TryNextNode --> next
    one --> finish
    finish["Finalize: NoNodesAttempted / Cancelled /<br/>MaxTimeoutReached / MaxRetriesReached / bad response, as a TransportException<br/>when ThrowExceptions is set"] --> done([Response])
```

### How to read the diagram

Start at **Request** and follow the arrows. A diamond is a question and a rectangle is an action. Each question has a label on every arrow that leaves it.

1. **Bind configuration.** The transport merges the per-request configuration with the transport configuration. A value on the request wins.
2. **First sniff.** On the first use of a pool that can sniff, the transport asks the cluster for its nodes.
3. **Single node shortcut.** A pool with one node that does not ping or reseed takes the short path: one call, and one retry if a pooled connection was already closed by the server.
4. **The loop.** Otherwise the transport repeats *NextNode*, *TryNodeAsync* and *NodeOutcome*. The loop ends on `Succeeded`, on `Stop`, or when the budget runs out.
5. **Finalize.** The transport decides how the request ended and builds the response. With `ThrowExceptions` on, a failure becomes a `TransportException`.

### What to notice

- The budget is `MaxRetries + 1` attempts, and `MaxRetryTimeout` read with a 2% margin. Each request has its own budget. Requests never share one.
- The loop exits through `NodeOutcome`. `TryNextNode` goes back to the question. `Stop` leaves the loop for failures that another node cannot fix.

## Level 2: one node

*TryNodeAsync* is one turn of the loop. It prepares the node, calls it, and decides what the answer means.

```mermaid
flowchart TD
    a(["TryNodeAsync(node)"]) --> stale{"Cluster info stale?<br/>(SniffInformationLifeSpan)"}
    stale -- yes --> sniffStale["Sniff (SniffOnStaleCluster)"] --> ping
    stale -- no --> ping{"Pinging enabled and<br/>node IsResurrected?"}
    ping -- yes --> doPing["Ping (separate, short timeout)"]
    doPing -- "401" --> stop
    doPing -- fails --> failed
    doPing -- ok --> callNode
    ping -- no --> callNode["Call the product endpoint"]
    callNode -- "401" --> stop
    callNode --> ok{"Success or a known error?"}
    ok -- yes --> alive["MarkAlive"] --> succeeded
    ok -- no --> cancelled{"Cancelled by the caller?"}
    cancelled -- yes --> stop
    cancelled -- no --> failed
    failed["MarkDead; sniff if SniffsOnConnectionFault<br/>(a reseed makes NextNode start from a fresh view)"] --> tryNext
    succeeded([NodeOutcome.Succeeded])
    tryNext([NodeOutcome.TryNextNode])
    stop([NodeOutcome.Stop])
```

### How to read the diagram

A turn has up to four steps, in this order. A step that does not apply is skipped.

1. **Sniff if stale.** When the cluster information is older than `SniffLifeSpan`, the transport sniffs before it calls the node. This is housekeeping: when the sniff fails, the audit trail records `SniffFailure` and the call goes on.
2. **Ping if due.** When pings are on and the node is `Untested` or `Resurrected`, the transport sends a short `HEAD /` first. A node that fails the ping is marked dead.
3. **Call.** The transport sends your request to the node.
4. **Settle.** The answer is a success or a known error, or it is a failure. A success marks the node alive. A failure marks it dead, and the transport sniffs if `SniffOnConnectionFault` is on.

The turn ends in one of three outcomes: `Succeeded`, `TryNextNode`, or `Stop`.

### What to notice

- **A `Stop` is for failures that another node cannot fix.** These are bad credentials (on the ping or on the call), an unrecoverable pipeline failure, and a cancellation. None of them marks the node dead.
- **A known error is an answer.** A `400`, a `404` or a `500` goes back to you as the answer of the node that gave it. Only `502`, `503`, `504`, no answer, and an unexpected content type move on to the next node.
- **A cancellation is decided by your token.** A request that ran out of time is `BadRequest` or `MaxTimeoutReached`, never `Cancelled`. See [failures and cancellation](failures-and-cancellation.md).
- **Only one sniff per pool runs at a time.** A request that finds one running continues with the nodes it has.

In code, the turn is a walk over `NodeStep`: `SniffIfStale`, `PingIfDue`, `Call`, `TakeOutOfRotation`, `Settle`, `Done`. The failure edges leave through exceptions that `RequestAsync` classifies. The single-node path is a separate, shorter loop on purpose: it never pings, sniffs, or marks a node.

## A worked example

A cluster has three nodes, `es-1`, `es-2` and `es-3`, in a `StaticNodePool` with the Elasticsearch product registration, so pings are on. `es-2` is down, and the transport does not know yet. You send four `GET /logs/_search` requests in a row. The table is the audit trail of each request, taken from a virtual cluster that fails every ping to `es-2`.

| Request | Audit events | What happened |
|---|---|---|
| 1 | `PingSuccess` `es-1`, `HealthyResponse` `es-1` | `es-1` was never used, so the transport pinged it first. It answered, and the call went through. |
| 2 | `PingFailure` `es-2`, `PingSuccess` `es-3`, `HealthyResponse` `es-3` | The pool offered `es-2`. The ping failed, so the transport marked `es-2` dead and moved to `es-3`. That node is new too, so the ping came first. |
| 3 | `HealthyResponse` `es-1` | `es-1` is alive, so no ping. `es-2` is out of rotation. |
| 4 | `HealthyResponse` `es-3` | The same for `es-3`. |

Each request returned a `200`. The failed ping on request 2 cost a refused connection, not the request. Requests 3 and 4 never touched `es-2`. When its deadline passes, the pool offers `es-2` again as `Resurrected`, and the transport pings it before it sends a real request.

::::{note}
A `SniffingNodePool` adds steps. After the failed ping, the transport also sniffs, because `SniffOnConnectionFault` is on, and the audit trail shows `SniffOnFail` and `SniffSuccess`. The sniff reseeds the pool with the nodes that the cluster reports, and that gives each node a fresh state.
::::

Print `response.DebugInformation` to see this trail for any request. See [diagnostics](../usage/diagnostics.md).

## Level 3: the detail flows

The next diagram combines levels 1 and 2 into one picture. A request ends in one of six ways: **Success**, **Bad Auth**, **Bad Response**, **Max Retry**, **Retry Timeout** or **Bad Sniff**. The red boxes are those exits. Ping, Sniff Cluster and Bad Response are steps used on the way, and each has a flow of its own after the diagram.

`DiagramSpec` (in `tests/Elastic.Transport.Properties.Tests`) is these flows written as a small program. `DiagramProperties` generates requests (pool kinds, node answers, pings, sniffs, retry and time budgets) and checks that the transport makes the same calls and ends the same way, for the sync and the async path.

### A request, in full

```mermaid
flowchart TD
    clientCall([Client call]) --> first{"First use of the pool,<br/>and SniffsOnStartup?"}
    first -- yes --> sniff0["Sniff Cluster"]
    sniff0 -- failed --> badSniff
    sniff0 -- ok --> select
    first -- no --> select
    select{"Select node:<br/>budget left?"}
    select -- "no" --> ended
    select -- yes --> stale{"Cluster information stale?<br/>(SniffInformationLifeSpan)"}
    stale -- yes --> sniff1["Sniff Cluster<br/>(housekeeping: a failure is only noted)"] --> needsPing
    stale -- no --> needsPing{"Needs pinging?<br/>(pings enabled, node IsResurrected)"}
    needsPing -- yes --> ping["Ping"]
    ping -- ok --> es
    ping -- "401" --> badAuth
    ping -- failed --> badResponse
    needsPing -- no --> es["Call the node"]
    es --> valid{"Valid response?<br/>(success, or a known error)"}
    valid -- yes --> stable["Mark node alive"] --> success
    valid -- "401" --> badAuth
    valid -- no --> badResponse["Bad Response"]
    badResponse --> retriable{"Retriable?<br/>(502, 503, 504, no answer,<br/>unexpected content type)"}
    retriable -- no --> exitBadResponse
    retriable -- yes --> bad["Mark node dead<br/>(out of rotation)"]
    bad --> fault{"SniffsOnConnectionFault?"}
    fault -- yes --> sniff2["Sniff Cluster, from another node"] --> select
    fault -- no --> select
    ended{"Why?"} -- "elapsed >= 98% of MaxRetryTimeout" --> retryTimeout
    ended -- "attempts reached MaxRetries, MaxRetries > 0" --> maxRetry
    ended -- "no node to ask, or MaxRetries is 0" --> exitBadResponse

    success([Success]):::success
    badAuth([Bad Auth]):::error
    exitBadResponse([Bad Response]):::error
    maxRetry([Max Retry]):::error
    retryTimeout([Retry Timeout]):::error
    badSniff([Bad Sniff]):::error
```

*Select node* is `NextNode`. The pool view hands out alive nodes, and dead ones that are due for another try. The budget is `MaxRetries + 1` attempts. When you configure no `MaxRetries`, the budget is every node of the pool, and never less than the pool allowed when the request started.

*Retriable* means an answer that another node might not give. A `400` or a `500` is not retriable: the response is returned as the answer of the node that gave it.

### Ping

```mermaid
flowchart TD
    a(["Needs pinging"]) --> head["HEAD / on the node<br/>(its own, shorter timeout: PingTimeout)"]
    head --> r{"Answer"}
    r -- "2xx" --> ok(["Call the node"])
    r -- "401" --> auth([Bad Auth]):::error
    r -- "anything else, or none" --> failed["Ping failed:<br/>node out of rotation (marked dead)"]
    failed --> sniff{"SniffsOnConnectionFault?"}
    sniff -- yes --> s["Sniff Cluster, asking a node other than the one that failed"] --> next(["Select the next node"])
    sniff -- no --> next
```

A ping is a `HEAD /` with its own, shorter timeout (`PingTimeout`). A failed ping takes the node out of rotation, and the sniff that may follow does not ask that node again.

### Sniff

```mermaid
flowchart TD
    a(["Sniff Cluster"]) --> accepts{"Does the pool accept updates?<br/>(SupportsReseeding)"}
    accepts -- no --> done([Done])
    accepts -- yes --> one{"A sniff already<br/>running on this pool?"}
    one -- yes --> done
    one -- no --> each["For each node in rotation<br/>(every node when all are dead)"]
    each --> ask["GET _nodes/http,settings"]
    ask --> valid{"Valid response?"}
    valid -- "401" --> badSniff
    valid -- no --> more{"Another node?"}
    more -- yes --> each
    more -- no --> badSniff
    valid -- yes --> nodes{"Lists nodes?"}
    nodes -- yes --> reseed["Reseed the pool<br/>(the request walks the new view)"] --> done
    nodes -- no --> keep["Keep the pool as it is"] --> done
    badSniff([Bad Sniff]):::error
```

A sniff tries every node in rotation in turn and fails only when all of them have failed. Bad credentials end it at once. A sniff on startup that fails ends the request as **Bad Sniff** (`CouldNotStartSniffOnStartup`). A sniff in the middle of a request is housekeeping.

A sniff that lists no nodes is an answer. The pool keeps the nodes it has. A successful sniff during a request asks that request, and only that request, to restart its walk from the new view.

### Bad response

```mermaid
flowchart TD
    a(["Bad Response"]) --> mark["Mark the node dead<br/>(until = now + back-off, failed attempts + 1; nothing changes if it is dead already)"]
    mark --> sniff{"SniffsOnConnectionFault?"}
    sniff -- yes --> s["Sniff Cluster"] --> handled
    sniff -- no --> handled([Handled: select the next node])
```

The back-off grows with the failed attempts, from `DeadTimeout` up to `MaxDeadTimeout`. A node that comes back is pinged first. See [node health](node-health.md).

## Rules that explain surprising results

- **The exit says what ended the request.** A `400`, a `500` or bad credentials end the request as the answer of the node that gave it, however many nodes were tried. Max Retry and Retry Timeout appear only when the retries or the time ran out.
- **A node that answers `401` is up.** It stays in rotation, and the request ends as Bad Auth.
- **Max Retry also ends a request that runs out of nodes.** When a pool of dead nodes offers one node as a probe, the request can stop after `MaxRetries` attempts, one fewer than its budget.
- **Stale cluster information is checked before every node,** the first one included.

## The audit trail

Every step in these diagrams is an event in the audit trail of the response (`ApiCallDetails.AuditTrail`): `SniffOnStartup`, `PingSuccess`, `PingFailure`, `HealthyResponse`, `BadResponse`, `BadRequest`, `MaxRetriesReached`, `MaxTimeoutReached`, `SniffSuccess`, `SniffFailure`, and the rest of `AuditEvent`. A node that answered with a refusal is a `BadResponse`. A node that gave no answer is a `BadRequest`. The trail is on the response whichever step the request ended on. See [diagnostics](../usage/diagnostics.md).

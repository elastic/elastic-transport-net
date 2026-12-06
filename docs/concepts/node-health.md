---
navigation_title: Node health
---

# Node health

The transport remembers which nodes failed. That memory is what makes failover cheap: a request does not spend its time budget on a node that failed a moment ago.

Each node is in one of four states. The state lives on the node as a single value, and the transport changes it with an atomic swap, so concurrent requests cannot leave it half updated.

## The four states

```mermaid
stateDiagram-v2
    [*] --> Untested
    Untested --> Alive: MarkAlive
    Untested --> Dead: MarkDead
    Alive --> Dead: MarkDead
    Dead --> Dead: a request that failed on it (no change)
    Dead --> Resurrected: pool offers it again (deadline passed, or every node is dead)
    Resurrected --> Alive: MarkAlive
    Resurrected --> Dead: MarkDead (failed attempts + 1)
    Alive --> Untested: pool offers it again, so it is pinged first
    Untested: Untested (alive, pinged before first use)
    Alive: Alive (no failures)
    Dead: Dead (until, failed attempts)
    Resurrected: Resurrected (until, failed attempts)
```

### How to read the diagram

Every node starts at **Untested**. The first successful call moves it to **Alive**. A failed call moves it to **Dead**, and the node then carries a deadline: the time before which the pool does not offer it.

When the deadline passes, the pool offers the node again, and the node becomes **Resurrected**. A resurrected node is a suspect. The transport pings it before it sends a real request. A good ping and a good call return the node to **Alive**. A failure sends it back to **Dead** with one more failed attempt, and the deadline moves further away.

### What to notice

- A node that is **Dead** and fails again does not change. Requests that were already in flight when the node went down all fail, and they count as one outage. If each counted as a failed attempt, a node that was down for seconds would stay out for half an hour.
- A **Resurrected** node that fails goes one attempt further. The back-off grows only when the node proves unhealthy again.
- A node that answers `401` is not dead. It is up, and your credentials are wrong. See [failures and cancellation](failures-and-cancellation.md).
- A caller that cancels a request says nothing about the node it was waiting for, so a cancellation never marks a node dead.

| State | `IsAlive` | `IsResurrected` (ping first) | `FailedAttempts` |
|---|:-:|:-:|---|
| `Untested` | yes | yes | 0 |
| `Alive` | yes | no | 0 |
| `Dead` | no | no | 1 or more |
| `Resurrected` | no | yes | 1 or more, kept so the back-off continues |

## The back-off

The time a node stays dead grows with its failed attempts. It starts at about a minute and a half, doubles every two failed attempts, and stops at 30 minutes. `DeadTimeout` changes the start, and `MaxDeadTimeout` changes the limit.

```csharp
var settings = new TransportConfigurationDescriptor(pool)
    .DeadTimeout(TimeSpan.FromSeconds(10))
    .MaxDeadTimeout(TimeSpan.FromMinutes(5));
```

When every node in the pool is dead, the pool offers all of them. A request that tries a node that might have recovered is better than a request that fails without trying.

## Where you see it

- `Node.IsAlive`, `Node.IsResurrected`, `Node.FailedAttempts` and `Node.DeadUntil` expose the state.
- Each `Audit` in the [audit trail](../usage/diagnostics.md) records the node and the event.
- The `elastic.transport.nodes` gauge and the `elastic.transport.node.dead` and `elastic.transport.node.recovered` counters in [metrics](../usage/metrics.md) show alive and dead nodes over time.

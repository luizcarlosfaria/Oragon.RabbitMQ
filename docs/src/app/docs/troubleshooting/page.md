---
title: Troubleshooting
nextjs:
  metadata:
    title: Troubleshooting
    description: Diagnose common Oragon.RabbitMQ issues.
---

Start by locating the stage that failed: startup, deserialization, handler processing, result execution, or shutdown. {% .lead %}

---

## Startup fails

Check that `IConnection`, `IAmqpSerializer`, handler services, queue names, and topology declarations are registered before the host starts.

## Messages repeat immediately

Avoid using `Nack(true)` as a delay mechanism. Use DLX, delayed exchange, or `RequeueToTail` when the goal is to move a message behind newer work.

## Dynamic consumer never stops

Every dynamic request must have at least one effective stop rule. Check `MaxMessages`, `MaxDuration`, `IdleTimeout`, `StopAfterInitialQueueLength`, or cancellation.

## Shutdown is too abrupt

Enable `WithGracefulShutdown(...)` and set a drain timeout appropriate for handler duration. Without it, `StopAsync` still waits for the admitted handlers, but only up to the default 30 second budget, and the handler token is not canceled by the stop.

## A handler is stuck during shutdown

When the shutdown budget (`DrainTimeout`, or 30 seconds by default) expires, the stuck handler is abandoned: it keeps running in the background, its ack fails on the closed channel, and the broker redelivers the message. Look for the warning logs (QueueConsumer EventId 17, handler abandoned; EventId 18, closing the channel with handlers still running) and make the handler observe `IAmqpContext.CancellationToken`.

## The channel close is abandoned

Log event 22 (`ChannelCloseAbandoned`) means the broker did not confirm the close within the close reserve (20% of the budget, at least 1 second, at most half). The close continues in the background and no message is lost: the broker returns the unsettled deliveries when it processes the close or detects the lost connection (heartbeat timeout). Check broker and network health.

## The whole connection freezes on shutdown

In RabbitMQ.Client 7.x, a consumer callback that never returns blocks the close-ok in the reader loop and freezes the entire connection, affecting every channel on it. Inline continuations after `CloseAsync` can also deadlock the reader loop when user code blocks synchronously. Never block synchronously in handlers or hooks, and bound slow work with timeouts. In particular, an async handler that blocks before its first `await` (`.Result`, `Thread.Sleep`, synchronous I/O) runs inline on the dispatcher thread and cannot be abandoned by the shutdown budget.

## A dynamic cycle ends as Interrupted or Faulted

Any channel shutdown, including code 200 (the owner closed the connection), ends the cycle as `Interrupted`. Only a broker `404` is `QueueMissing`; other failures (for example `403`) are `Faulted` with `HasPendingWork` `true`. Check `result.Exception`.

## Stop takes as long as DrainTimeout

With `WaitForInFlightMessages`, the stop waits for the cancel-ok and for every dispatched delivery. In tests that mock `IChannel`, simulate the cancel-ok (`UnregisteredAsync`), otherwise the stop waits for the whole `DrainTimeout`.

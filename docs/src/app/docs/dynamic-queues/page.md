---
title: Dynamic queues
nextjs:
  metadata:
    title: Dynamic queues
    description: Consume runtime-selected queues for a bounded window.
---

`IAmqpDynamicQueueConsumer` consumes a queue selected at runtime until one stop rule is reached. {% .lead %}

---

## Request

```csharp
await dynamicConsumer.ConsumeAsync(
    new DynamicQueueConsumeRequest<WorkMessage>
    {
        QueueName = workQueue,
        MaxMessages = 100,
        MaxDuration = TimeSpan.FromMinutes(2),
        IdleTimeout = TimeSpan.FromSeconds(10),
        StopAfterInitialQueueLength = true,
        PrefetchCount = 10,
        MaxLocalConcurrency = 4,
        ShutdownBudget = TimeSpan.FromSeconds(30),
        OnMessageAsync = async (message, context) =>
        {
            var service = context.ServiceProvider.GetRequiredService<WorkService>();
            await service.HandleAsync(message, context.CancellationToken);
            return AmqpResults.Ack();
        },
    },
    cancellationToken);
```

At least one stop rule must be effective: max messages, max duration, idle timeout, initial queue length, or external cancellation.

## Stop rules

| Rule | Stops when |
| --- | --- |
| `MaxMessages` | The requested number of deliveries was admitted and settled |
| `MaxDuration` | The total consumption window elapsed |
| `IdleTimeout` | The consumer was idle for the configured interval since the last processed message |
| `StopAfterInitialQueueLength` | The initial ready-message snapshot was processed |
| `CancellationToken` | The caller requests a graceful stop (final status `Interrupted`) |

Rules are combinable. The first one reached determines the final status. `StopAfterInitialQueueLength` uses the ready count observed by `QueueDeclarePassiveAsync` at the start of the cycle; it does not include unacked messages and it does not reserve future messages published by concurrent producers. If that snapshot is zero, the final status is `Empty`.

`MaxMessages` by itself stops only after that many deliveries are processed. If the queue can become quiet before the limit is reached, combine it with `IdleTimeout`, `MaxDuration`, or `StopAfterInitialQueueLength` so the cycle has a deterministic quiet-path exit.

`IdleTimeout` means "idle time since the last processed message". The clock counts from the end of the processing (handler plus settlement) of the last message, never from the reception of a delivery, and it does not run while a message is in progress. With `MaxLocalConcurrency` greater than 1, it only starts when the last in-flight message finishes. Before the first message, it counts from the moment the consumer is registered (`BasicConsume`). It is not a replacement for a maximum duration: combine it with `MaxDuration` when a hard upper bound is required.

`PrefetchCount` is clamped to `[1, MaxMessages]` when `MaxMessages` is set, because a larger prefetch is unreachable within the cycle and only increases the number of unacknowledged deliveries that the channel close has to return.

## Graceful stop and shutdown budget

Every stop rule, the broker canceling the consumer, and the caller's `CancellationToken` end the cycle the same way: the consumer stops accepting new messages, the messages already in progress are allowed to finish and settle, the channel is closed, and only then the result is built.

- The `CancellationToken` passed to `ConsumeAsync` is a **graceful stop request**, not an abort. The message being processed finishes and is acked. The final status is still `Interrupted`.
- Stop rules (`MaxMessages`, `MaxDuration`, `IdleTimeout`, `StopAfterInitialQueueLength`, external token) do **not** cancel the handler. The `IAmqpContext.CancellationToken` seen by the handler is canceled only when the `ShutdownBudget` is exhausted.
- `ShutdownBudget` (default 30 seconds, must be greater than zero) is a single budget that starts when the stop is requested. It is split in two: the **drain** (the budget minus the close reserve) bounds the `BasicCancel` and the wait for in-flight messages; the **close reserve** (20% of the budget, at least 1 second, at most half of it) bounds the channel close. If the broker does not confirm the close by the end of the budget, the close is abandoned in the background and `ConsumeAsync` returns anyway; the broker returns the unacknowledged deliveries when it processes the close or detects the lost connection (heartbeat).
- Deliveries received after the stop are not processed and do not receive an individual `BasicNack`. They stay unacknowledged and the channel close returns all of them to the queue at once, preserving order. They are not counted in `MessagesReceived`.
- If the budget is exhausted while a handler is still running, the channel is closed anyway. The stuck handler is abandoned, its late ack fails, and the message is redelivered (at-least-once). `InFlightDrainTimedOut` is set on the result.
- **Any** channel shutdown interrupts the cycle as `Interrupted`, including code 200 (a normal close of the connection by its owner). It never leaves the cycle waiting for a stop rule that cannot happen anymore.
- The handler runs **inline** on the consumer callback. A handler that is awaiting something is abandoned when the drain is exhausted. A handler that **blocks before its first `await`** (`.Result`, `.Wait()`, `Thread.Sleep`, synchronous I/O) cannot be abandoned and can freeze every channel of the connection until it returns; run blocking code after `await Task.Yield()` or inside `Task.Run`.
- `context.Request.Body` is a pooled copy, valid only until the end of the processing (handler plus settlement). Copy it (`ToArray()`) if it must outlive the handler.

`MaxDuration` is the duration of the consumption window; the worst-case duration of a cycle is `MaxCycleDuration` (`MaxDuration + ShutdownBudget`, `null` when `MaxDuration` is not set). The actual guarantee is that `ConsumeAsync` returns, **not counting `AfterStopAsync`**, within `max(MaxDuration, setup) + ShutdownBudget`, where setup is connection, channel, passive declare, `BeforeStartAsync` and `basic.consume`. Use `MaxCycleDuration` as the base for the TTL of any external lease or distributed lock, plus slack for an abandoned close (heartbeat timeout) when that case matters (see [Application gates](/docs/application-gates)).

Pass `context.CancellationToken` to downstream calls so handlers can finish promptly when the budget is exhausted.

## Channel and concurrency

When the request does not provide a `ChannelFactory`, the consumer creates its channel with `consumerDispatchConcurrency` equal to `MaxLocalConcurrency`, so messages are actually processed in parallel. With a custom `ChannelFactory`, the channel is used as-is and its dispatch concurrency is the factory owner's responsibility.

## Connections

The request can provide `Connection`, `ConnectionFactory`, or `ChannelFactory`. If not provided, the consumer uses the current `IAmqpContext` connection when available, then DI `IConnection`.

This allows attention-style flows where the attention message arrives through one RabbitMQ connection while the dynamic work queue is consumed through another connection selected by the application.

The dynamic consumer closes the channel it creates for the cycle. Connections returned by `Connection`, `ConnectionFactory`, the current AMQP context, or DI remain application-owned and are not disposed by the dynamic consumer.

## Hooks

`BeforeStartAsync` receives the queue name, initial ready count, metadata, and `IServiceProvider`. It can return:

| Decision | Behavior |
| --- | --- |
| `Allow()` | Start consuming |
| `Skip()` | Stop without opening a consumer |
| `Defer(delay)` | Stop and report a deferred cycle |
| `Fail(exception)` | Stop with a faulted result |

Failures to obtain the connection or the channel are returned as a result (`Faulted`, or `Interrupted` when the caller canceled) instead of being thrown, and `AfterStopAsync` runs for them too.

`AfterStopAsync` receives the final `DynamicQueueConsumeResult`, metadata, and `IServiceProvider`. Use it for metrics, releasing application-owned leases, or scheduling follow-up work.

The hook runs exactly once per call, **after** the consumption channel is closed (the broker has already taken back every unacknowledged delivery), which makes it the right place to release an external lease. It always receives `CancellationToken.None`, on every path. A hook that hangs holds the return of `ConsumeAsync`, and exceptions thrown by the hook propagate to the caller, so bound slow work with your own timeout.

## Result

`DynamicQueueConsumeResult` reports the queue name, final status, initial and remaining ready counts, elapsed time, ack/nack/reject counters, and failure information. `QueueMissing` and `Empty` are normal operational statuses, not exceptions that crash the host.

- Status mapping for failures: only a broker `404` becomes `QueueMissing`. `AlreadyClosedException` or cancellation becomes `Interrupted`. Anything else (for example `403` on an exclusive queue or access refused) becomes `Faulted`. `HasPendingWork` is `true` whenever the remaining count is unknown or positive, which is always the case for setup failures (a `403` never reaches the count), because the backlog is still there; a handler fault on a queue that was drained to zero reports `false`.
- `RemainingReadyCount` is counted **after** the channel close, on a new short-lived channel, so deliveries returned by the close are included. It is `0` when the queue no longer exists and `null` when the count failed or the budget was exhausted.
- `BrokerCanceledConsumer` is `true` only when the broker actually canceled the consumer (queue deleted, policy change). A cancel issued by the consumer itself never sets it.
- `InFlightDrainTimedOut` is `true` when the shutdown budget was exhausted before the in-flight messages finished. There is no flag for an abandoned channel close: the result does not tell whether the broker confirmed it.
- `HasPendingWork` tells whether another cycle is worthwhile. It is `true` when `InFlightDrainTimedOut` is `true`; `false` for `Skipped` and `QueueMissing`; `true` for `Deferred` and `Interrupted`; otherwise `true` when `RemainingReadyCount` is unknown or greater than zero. It errs on the side of `true`: an extra cycle is cheap, idle backlog is not.

## Related demo

Run `13-dynamic-queue-consumer` from `samples/Demos` for the stop-rule lab.

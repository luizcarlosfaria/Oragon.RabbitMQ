---
title: Lifecycle and shutdown
nextjs:
  metadata:
    title: Lifecycle and shutdown
    description: Understand startup, stop, and graceful shutdown behavior.
---

Consumer lifecycle is tied to the .NET host. Graceful shutdown is opt-in. {% .lead %}

---

## Startup

On startup, the consumer resolves connection and serializer services, creates a channel, runs optional topology initialization, checks queue availability, and starts consuming.

The consumer validates handler bindings during startup. Missing services, ambiguous message parameters, unsupported MVC binding attributes, or invalid descriptor configuration fail early instead of surfacing as silent message loss.

## Graceful shutdown

```csharp
app.MapQueue("orders", handler)
    .WithGracefulShutdown(options =>
    {
        options.CancelContextTokenOnStop = true;
        options.WaitForInFlightMessages = true;
        options.DrainTimeout = TimeSpan.FromSeconds(30);
    });
```

`CancelContextTokenOnStop` cancels the token exposed through `IAmqpContext` as soon as the stop begins, and it closes the admission immediately: no further delivery is admitted, so the exact drain of the dispatcher buffer (see `WaitForInFlightMessages`) is turned off. `WaitForInFlightMessages` makes the stop also process every delivery already dispatched to the client, including those buffered behind the one in progress. `DrainTimeout` is the shutdown budget: it limits `BasicCancelAsync`, the wait for the handlers and their settlement, and, through a separate close reserve, the channel close.

`StopAsync` **always** waits for the handlers already admitted, up to the budget (`DrainTimeout`, or 30 seconds by default) or the host shutdown timeout, whichever comes first. The wait cannot live in `DisposeAsync`: the DI container disposes the connection and the singletons before `ConsumerServer` (Microsoft DI disposes in the reverse order of resolution), so by then the handlers would be running against a dead connection. `DisposeAsync` only cancels the handler token, cancels the abort and closes the channel.

The `BasicCancel` is sent even when the host stop token is already canceled; that token only limits how long `StopAsync` waits. A `QueueConsumer` cannot be restarted after the stop (`InvalidOperationException`).

### Two tokens: handler and settlement

The handler and the settlement (ack, nack, reply, forward) use separate tokens:

- the **handler token** (`IAmqpContext.CancellationToken`) is canceled by the stop (when `CancelContextTokenOnStop` is set), by the dispose and by the expiry of the budget;
- the **settlement token** is bounded only by the budget. A handler that finishes within the budget acks normally, even during the dispose, and a handler that observes the canceled token and still returns a terminal `IAmqpResult` has that result executed (`Ack`, `Reject`, `Forward`, `RequeueToTail`).

Once the budget expires, **nothing is settled**: no failure policy runs and `Forward`/`Reply` do not publish. The delivery returns to the queue when the channel closes.

With all options enabled, shutdown follows this order:

1. stop accepting new deliveries by canceling the broker consumer (sent even if the host token is already canceled);
2. cancel the handler context token;
3. let terminal results complete broker operations inside the budget;
4. wait for the in-flight handlers, including deliveries that the client had already received and queued internally before the cancel (unless `CancelContextTokenOnStop` closed the admission);
5. close the channel when all in-flight work finishes or the budget expires.

### Channel close reserve

The channel close is bounded by a **close reserve**: 20% of the budget, at least 1 second and at most half of it. With `MapQueue`, the reserve is added on top of `DrainTimeout`, so the handlers keep the whole `DrainTimeout`. If the broker does not confirm the close in time, the close is abandoned in the background (log event 22). The broker returns the unsettled deliveries when it processes the close or when it detects the lost connection (heartbeat), so no message is lost. A `DrainTimeout` larger than `int.MaxValue` milliseconds is clamped.

### Deliveries not yet handed to the handler

Deliveries already received by the RabbitMQ client but not yet handed to the handler do not run after the stop. Without `WaitForInFlightMessages` this applies from the start of the stop; with it, from the end of the drain (so every delivery dispatched before the cancel is processed first, and the stop may take up to `DrainTimeout`). Those deliveries are not settled: they are returned to the queue when the channel closes.

### Stuck handlers

If the budget expires while a handler is still running, Oragon.RabbitMQ logs a warning and abandons that handler. The handler keeps running in the background, but its settlement fails on the closed channel and the broker redelivers the message (at-least-once). Oragon.RabbitMQ does not kill handler tasks and does not invent an `Ack` or `Nack` for a message that is still running. Handlers should be idempotent and should observe `IAmqpContext.CancellationToken`.

Async handlers start inline on the dispatcher thread; synchronous handlers go to the thread pool. A handler that **blocks before its first `await`** (`.Result`, `.Wait()`, `Thread.Sleep`, synchronous I/O) cannot be abandoned by the budget: it holds the consumer callback and can freeze the whole connection at shutdown. Move blocking work after an `await Task.Yield()` or into `Task.Run`.

### Message body lifetime

The body of the delivery is copied to an `ArrayPool` buffer that is valid only until the **end of the processing** (handler plus settlement). Do not keep `Request.Body` (or the `ReadOnlyMemory<byte>`) after the handler returns; copy it (`ToArray()`) if it must outlive the handler.

### Cancellation during shutdown

The handler token (`IAmqpContext.CancellationToken`) is also canceled when the shutdown budget expires and on dispose, even without `CancelContextTokenOnStop`. When a handler canceled by the consumer throws `OperationCanceledException` (an `AggregateException` wrapping a single `OperationCanceledException`, as thrown by a synchronous handler calling `.Wait()`, counts the same), the message is not settled and returns to the queue on channel close; it does not reach `WhenProcessFail` (no dead-lettering, no discard). A result (`Ack`, `Reply`, `Forward`) canceled by the consumer token during shutdown does not run `WhenResultExecutionFail` either. An `OperationCanceledException` from user code with the consumer token intact still goes to `WhenProcessFail`.

### Details

- `StopAsync` does not throw `OperationCanceledException` when the host stop token or the budget cancels the `BasicCancel`, in any mode.
- `DisposeAsync` does not wait for handlers (the wait belongs to `StopAsync`): it cancels the handler token, cancels the abort and closes the channel asynchronously, bounded by the close reserve. A handler that finishes inside the budget still acks, even during the dispose.
- If the channel or connection is already closed when the stop sends the `BasicCancel`, the cancel is skipped and logged (event 21): the broker already canceled the consumer.
- `ConsumerServer` stops all consumers in parallel, so their `DrainTimeout` values do not add up. A failure in one consumer does not interrupt the stop of the others; several failures are surfaced as an `AggregateException`.
- Cost per message: one copy of the body into a pooled buffer. Async handlers start inline; only synchronous handlers hop to the thread pool.
- Mocks of `IChannel` used with `WaitForInFlightMessages` must simulate the cancel-ok (`UnregisteredAsync`); otherwise the stop waits for the whole `DrainTimeout`.

## Default behavior

Without `WithGracefulShutdown(...)`, the handler token is not canceled by the stop and the buffered deliveries are not processed, but `StopAsync` still waits for the handlers already admitted, under a shutdown budget of 30 seconds. It bounds `BasicCancel`, the wait for handlers and the channel close (through the close reserve). Handlers that do not finish within it are abandoned as described above.

## Ownership

When `WithConnection(...)` returns an application-owned singleton connection from DI, the consumer detaches event handlers but does not own the application lifecycle. When a descriptor creates its own connection, that descriptor is responsible for closing and disposing it.

Use `WithChannel((services, connection, ct) => ...)` when the application needs custom channel options, client-owned telemetry, or provider-specific setup before consumption starts.

## Related demo

Run `11-graceful-shutdown` from `samples/Demos` to inspect cooperative token cancellation and in-flight drain behavior.

---
title: Prefetch and concurrency
nextjs:
  metadata:
    title: Prefetch and concurrency
    description: Tune prefetch and handler concurrency.
---

Prefetch controls broker-side buffering. Dispatch concurrency controls how many deliveries can be processed locally at the same time. {% .lead %}

---

## Conservative default

```csharp
app.MapQueue("orders", handler)
    .WithPrefetch(1)
    .WithDispatchConcurrency(1);
```

This is the safest shape when ordering, idempotency, or external side effects matter.

## Parallel processing

```csharp
app.MapQueue("orders", handler)
    .WithPrefetch(20)
    .WithDispatchConcurrency(4);
```

Use higher values only when handlers are thread-safe and messages can be processed independently.

## Dynamic queues

`DynamicQueueConsumeRequest<T>` has both `PrefetchCount` and `MaxLocalConcurrency`. This allows a temporary consumer to drain a bounded slice without opening a permanent consumer for every queue.

When the consumer creates its own channel, it uses `consumerDispatchConcurrency` equal to `MaxLocalConcurrency`, so handlers really run in parallel. With a custom `ChannelFactory`, setting the dispatch concurrency is the responsibility of whoever creates the channel. The effective prefetch is clamped to `[1, MaxMessages]`. See [Dynamic queues](/docs/dynamic-queues).

## Where handlers run

Async handlers start inline on the dispatcher thread of the channel; synchronous handlers are moved to the thread pool. This keeps the hot path cheap, but a handler that **blocks before its first `await`** (`.Result`, `.Wait()`, `Thread.Sleep`, synchronous I/O) occupies the dispatcher thread, cannot be abandoned by the shutdown budget and can freeze the connection at shutdown. Dynamic queue handlers always run inline, so the same rule applies.

The message body is copied to a pooled buffer that is valid only until the end of the processing (handler plus settlement); do not keep `Request.Body` after the handler returns.

`CancelContextTokenOnStop` closes the admission as soon as the stop begins, so it disables the exact drain of the dispatcher buffer that `WaitForInFlightMessages` provides. See [Lifecycle](/docs/lifecycle).

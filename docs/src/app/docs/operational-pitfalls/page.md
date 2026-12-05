---
title: Operational pitfalls
nextjs:
  metadata:
    title: Operational pitfalls
    description: Avoid common RabbitMQ consumer mistakes.
---

Most production issues come from hidden ownership assumptions. {% .lead %}

---

## Avoid these traps

- Changing immutable queue arguments without an operational migration plan.
- Setting high prefetch and high concurrency for non-idempotent handlers.
- Using `Nack(true)` as a delay mechanism.
- Publishing a replacement message after acknowledging the source.
- Treating Redis locks or domain lifecycle state as library responsibilities.
- Writing handlers that are not idempotent: a handler abandoned after the shutdown budget (default 30 seconds) has its message redelivered, and a stuck handler can still run in the background.
- Setting `DrainTimeout` (or the 30 second default budget) shorter than the slowest handler.
- Blocking before the first `await` of a handler (`.Result`, `.Wait()`, `Thread.Sleep`, synchronous I/O): the handler starts inline on the dispatcher thread, cannot be abandoned by the shutdown budget and can freeze the connection at shutdown.
- Keeping `Request.Body` (or its `ReadOnlyMemory<byte>`) after the handler returns: it is a pooled buffer valid only until the end of the processing. Copy it when needed.
- Sizing the TTL of an external lease for a dynamic queue with `MaxDuration` alone: use `MaxCycleDuration` plus slack, and the heartbeat timeout when an abandoned channel close must be covered.
- Blocking synchronously in code that runs after a channel close: in RabbitMQ.Client 7.x it can deadlock the reader loop.
- Forgetting that classic queues do not expose `x-delivery-count`.

Use explicit topology helpers, diagnostics, and failure policies to make these decisions visible in code.

---
name: dynamic-consumer-shutdown-model
description: Synchronization design + proven interleavings of DynamicQueueConsumer after the 2026-12-03 MessageFy port (stop != abort, single ShutdownBudget, admission gate)
metadata:
  type: project
---

Design ported from MessageFy AttentionQueueWorker on 2026-12-03 (user decisions, not up for debate). Code:
`src/Oragon.RabbitMQ/Consumer/DynamicQueues/DynamicQueueConsumer.cs` (`ConsumptionCycle`, `ConsumptionChannel`).

**Model**: every stop rule (MaxMessages, InitialQueueLength, MaxDuration timer, idle timer, caller token, broker
cancel, ANY channel shutdown incl. 200 — fixed 2026-12-04, a shared connection closed by its owner hung the cycle —,
handler fault) only calls `RequestStop(status)` (first status wins). Handler and settlement share `shutdownToken`,
canceled when the DRAIN part of `ShutdownBudget` expires (budget - close reserve); `CloseDeadline` fires at the full
budget and bounds close + count (MaxCycleDuration is now a real bound; close abandoned in background past it).
Sequence: RequestStop → arm both deadlines → canceledByClient=1 → BasicCancel(shutdownToken) → wait drained →
bounded close → SNAPSHOT counters/failure → count on NEW channel (skipped if shutdownToken fired) → AfterStop (once).
Setup (connection/channel creation included) runs inside the result mapping: only 404 → QueueMissing; AlreadyClosed
or caller OCE → Interrupted; anything else (403...) → Faulted. Processing runs via Task.Run (sync handlers abandonable).
Any exception after shutdownToken fired is the abort's consequence: no SetFailure, no nack.

**Proven invariants / interleavings**
- Admission (stop check + limit + inFlight++) and `stopping=true` are under one lock; the drained task is read under
  the lock after stop. Linearization ⇒ no handler is admitted after the drain was observed complete. MessageFy checks
  `IsStopping()` OUTSIDE its lock → race: D reads not-stopping; M stops, sees inFlight=0, closes; D processes after
  close (ack fails → duplicate). Fixed here; worth reporting back to MessageFy.
- Idle CTS touched only under the lock and only while !stopping ⇒ safe to dispose right after the stop with live
  callbacks. Initial arm after BasicConsume must be `if inFlight==0` under lock (a delivery may already be in flight).
- Limit-reaching message requests stop in `finally` BEFORE MarkFinished, so MarkFinished never re-arms idle and the
  limit status can't be overtaken by an idle stop.
- Rejected deliveries (post-stop / over limit) never touch inFlight/received/idle and are never settled.
- Never nack(requeue:false) when shutdownToken is canceled: the abort was ours; close requeues.
- SemaphoreSlim intentionally not disposed (waiters not in-flight can still Release after drain).
- Budget CTS `CancelAfter` must be arm-once (a second CancelAfter extends the budget).

**Test lesson**: timer rules armed after BasicConsume race the test's first delivery under full-suite thread-pool
starvation (old 100ms polling hid it). Deliver before BasicConsumeAsync completes (hold its Task, or deliver in the
mock Callback); use 30s upper bounds and lower-bound timing asserts only. Never assert completion ORDER of two
Task.Delay handlers (starvation reorders continuations) — drive order with TCSs. On this WSL box /mnt/p I/O can stall
the whole machine for minutes (testhost "Total tests: Unknown" aborts, trivial shell cmds time out) — treat
multi-minute test durations as environmental before hunting a product hang; confirm with `--blame-crash --blame-hang`.

- Budget-exhausted handler is ABANDONED by the dispatcher callback (processing task + body copy), otherwise the
  channel close-ok freezes the connection reader loop (see [[rabbitmq-client-7-internals]]). Unit mocks can't show
  this — only the integration test `DynamicConsumer_WhenShutdownBudgetIsExhausted_*` did.
- Inline-continuation deadlock (proven by dump): explicit `Task.CompletedTask` ForceYielding in a finally after the
  close in CloseAndDisposeChannelAsync (fixed 2026-12-04; ConfigureAwait(ForceYielding) on the pending CloseAsync was a
  no-op) and again before AfterStop/return.

User decision 2026-12-03: `AfterStopAsync` always receives `CancellationToken.None` (hook runs to completion; a hung
hook holds ConsumeAsync's return — documented).

Lesson: mocked unit tests validated a wrong premise about the client; for anything touching channel close/dispose
semantics, reproduce against the real broker (Testcontainers) with --blame-hang before claiming safety.

Related: [[rabbitmq-client-7-internals]]

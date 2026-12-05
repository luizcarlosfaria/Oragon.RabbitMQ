---
name: queue-consumer-shutdown-findings
description: QueueConsumer shutdown model (2026-12-04, release/1.10, revised after review) - wait in StopAsync, handler vs settlement token, dispose-time abort, bounded close, no restart; invariants and test lessons
metadata:
  type: project
---

Implemented 2026-12-04 on release/1.10 (ported from [[dynamic-consumer-shutdown-model]]), then revised the same day
after the dotnet-messaging-reviewer pass; the user decided A/B/C below (not up for debate).

**Model (current)**: admission (gate check + inFlight++) and gate close under one lock. Budget = DrainTimeout (clamped
to int.MaxValue ms) or 30s default, armed once at the first Stop/Dispose.
- StopAsync (once; `stopStarted` flag) ALWAYS waits for admitted handlers, bounded by budget AND host token. Exact drain
  (gate open until `deliveriesEnded` + idle) only with WaitForInFlightMessages && !CancelContextTokenOnStop; otherwise
  gate closes immediately. basic.cancel is SENT with abortToken only, its wait bounded by host token (abandoned task
  observed). AlreadyClosed/OperationInterrupted/ODE from basic.cancel = logged (event 21), detach still runs (finally).
- Tokens: handler token = linked(start token, abort); settlement token = abortToken ONLY (new AmqpContext per message).
  Dispose cancels only the handler token -> a handler finishing within budget acks normally (decision A).
- DisposeAsync: if not stopped -> close gate, cancel handler token, noWait basic.cancel, wait idle bounded by abort.
  If stopped -> cancel handler token, log leftovers. Then CANCEL ABORT (callbacks return, close is not held), close
  channel bounded by `GetCloseReserve(budget)` (20%, min 1s, max budget/2; decision C), dispose CTSs.
- Once abort fired: ExecuteResultAsync returns without settling (log 20); failures after abort log 20 only, never run
  the failure policy (no DLQ, no duplicate Error logs).
- Restart (StartAsync after a stop) throws InvalidOperationException.

**Hot path (user-approved perf trade-off 2026-12-04, after a benchmark showed +8..26% Mean / +20..60% alloc from
unconditional Task.Run + body ToArray)**: async handlers (`Dispatcher.IsAsynchronousHandler`, Task return type) start
INLINE; only sync handlers go to the pool (StartNew with a state object, no closure). Fast path skips WaitAsync when
the processing completed synchronously. Body copy from ArrayPool, returned in ProcessAdmittedAsync's finally AFTER the
settlement (Forward/Reply/RequeueToTail read Request.Body); abandoned processing keeps it until it ends. Documented
caveats: async handler blocking before its first await cannot be abandoned; body invalid after processing ends. Same
in the dynamic consumer (OnMessageAsync is always async -> always inline). Proven by probe: moving the wait back to
dispose made the container-owned-connection integration test dead-letter the message.
Measurement lesson (2026-12-04): the "+15..25% Small/Medium p100" residual was ENVIRONMENT DRIFT between sessions —
back-to-back BDN runs (baseline worktree, then working tree) showed -5.5%..+2.6%, and a 50k-message harness + EventPipe
profile showed identical msg/s with the consumer path <0.2% of samples (broker/IO bound). Never compare BDN runs from
different sessions; re-run the baseline back to back. Remaining cost: +~176 B/msg (BasicDeliverEventArgs copy +
settlement AmqpContext from the handler/settlement token split), with no measurable time impact.

**Why the wait moved to StopAsync (decision B)**: ConsumerServer is resolved by MapQueue BEFORE IConnection/singletons,
so MS DI disposes them FIRST; DisposeAsync-time waits ran against disposed deps -> ObjectDisposedException ->
nack(requeue:false) -> DLQ. Integration test `MapQueue_WhenContainerOwnsConnectionAndSingletons_*` registers the
connection via factory in DI (instances are never disposed by the container — the old tests hid the bug).

**Test lessons**: mocks must deliver cancel-ok from BasicCancelAsync for exact drain; mock IsOpen must flip to false
on CloseAsync or BoundedChannelClose takes the background-DisposeAsync path (sync Dispose verifications then fail).
Parallel ConsumerServer stop tests must block both stops. Shutdown-OCE resolver `ConsumerDescriptor.IsShutdownCancellation`
also unwraps AggregateException with a single OCE (sync handler `.Wait()`); never compare OCE.CancellationToken.

**How to apply:** keep these invariants when touching QueueConsumer; run QueueConsumerShutdownModelTests and
QueueConsumerShutdownIntegratedTests.

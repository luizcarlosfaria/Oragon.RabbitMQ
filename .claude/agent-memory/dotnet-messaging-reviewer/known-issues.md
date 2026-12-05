# Known correctness issues (as of 2026-06-15 review)

## DynamicQueueConsumer.cs
- After `QueueDeclarePassiveAsync` throws `OperationInterruptedException` (queue missing), RabbitMQ CLOSES the channel. The `finally` calls CloseChannelAsync which guards on IsOpen — OK. `TryGetRemainingReadyCountAsync` now counts AFTER the close, on a NEW channel (missing queue -> 0; failure or exhausted budget -> null).
- `noLocal: true` on BasicConsumeAsync (line ~325) AND in QueueConsumer.StartAsync (line 214). RabbitMQ does NOT implement no_local; silently ignored by broker. Misleading, not a hard failure.

## RabbitMQ.Client 7.x internals (relevant to DynamicQueueConsumer shutdown)
- `UnregisteredAsync` also fires on channel shutdown, not only on BasicCancel; do not treat it as proof of a broker/consumer cancel.
- A stuck consumer callback blocks the close-ok in the reader loop and freezes the entire connection (all channels).
- Inline continuations after `CloseAsync` can deadlock the reader loop if user code blocks synchronously.

## QueueConsumer.cs (MapQueue shutdown)
- Resolved (no longer issues): drain by polling, unbounded synchronous Dispose, stuck handler blocking dispose forever. Current model: shutdown budget (DrainTimeout, or 30s default), admission gate, handlers abandoned on budget expiry (late settlement fails, broker redelivers), ConsumerServer stops consumers in parallel.
- Review focus: mocks of IChannel with WaitForInFlightMessages must simulate cancel-ok (UnregisteredAsync); handlers must be idempotent (at-least-once on abandon).

## Findings from 2026-12-04 review of the release/1.10 shutdown rework
RESOLVED (the 8 important findings, fixed in the following round; do not re-report):
- Dynamic: ShutdownAsync ignored ReplyCode 200 -> now ANY channel shutdown (even 200) interrupts the cycle as Interrupted.
- Dynamic: handler started inline and unabandonable / MapQueue vs Dynamic asymmetry -> async handlers start inline in both, sync go to the pool; the remaining caveat (a handler that blocks before its first await cannot be abandoned) is documented, not a bug.
- Dynamic: every OperationInterruptedException mapped to QueueMissing -> only 404 is QueueMissing; AlreadyClosed/cancel = Interrupted; the rest (403...) = Faulted with HasPendingWork true.
- Dynamic: AfterStopAsync exactly once; connection/channel acquisition failures are now returned as results (Faulted/Interrupted), not thrown.
- BasicCancel is sent even with the host token already canceled (host token only limits the wait).
- QueueConsumer.DisposeAsync canceled settlement before the wait -> handler and settlement now use separate tokens; a handler finishing within the budget acks even during dispose.
- DI disposal order -> StopAsync always waits for admitted handlers (budget or host timeout); DisposeAsync only cancels the handler token/abort and closes the channel.
- MaxCycleDuration not an upper bound -> close bounded by a close reserve (20% of budget, min 1s, max half; abandoned in background); guarantee is ConsumeAsync returns, excluding AfterStopAsync, within max(MaxDuration, setup) + ShutdownBudget.

STILL OPEN:
- The close of the connection the consumer OWNS in DisposeAsync still uses the client's default 30s timeout (not bounded by the budget).
- ConsumerServer.DisposeAsync disposes consumers sequentially (StopAsync is parallel).
- DynamicQueueConsumeResult has no flag for an abandoned channel close (callers cannot tell whether the broker confirmed it; the lease TTL needs heartbeat slack).
- RESOLVED (2026-12-04): the suspected throughput gap of the new hot path was environment drift. Baseline and optimized code run back to back are within measurement error in all 18 ThroughputBenchmark cases; residual allocation is ~180 B/message on Small bodies (BasicDeliverEventArgs copy + separate settlement AmqpContext).

## QueueArguments
- Subclasses `Dictionary<string,object>` and is handed directly to QueueDeclare as IDictionary — caller can mutate broker-bound args. Mutable shared topology dictionary.

## QueueArgumentDiagnostics.ValuesEqual
- Numeric coercion via Convert.ToDecimal treats e.g. int 10 == long 10 == byte 10 as equal. Fine for x-max-priority but x-queue-type is string so unaffected. bool not in IsNumber list -> bool compared via .Equals (OK).

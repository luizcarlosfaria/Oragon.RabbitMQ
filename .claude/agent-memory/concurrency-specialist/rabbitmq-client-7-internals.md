---
name: rabbitmq-client-7-internals
description: Verified (decompiled + hang dumps, 7.2.1) RabbitMQ.Client behaviors that shutdown/drain code depends on - close-ok on reader loop awaits dispatcher workers, inline continuation deadlock, UnregisteredAsync triggers
metadata:
  type: reference
---

Verified by decompiling RabbitMQ.Client 7.2.1 and by hang dumps against a real broker (2026-12-03).
Tools: `ilspycmd` and `dotnet-dump` need `DOTNET_ROOT=/usr/lib/dotnet` (the ~/.dotnet runtime lacks 10.0).
Dumps: `dotnet test ... --blame-hang --blame-hang-timeout 25s`, then `dotnet-dump analyze <dmp> -c dumpasync -c "clrstack -all"`.

- **close-ok is processed on the CONNECTION READER LOOP and awaits the channel's dispatcher workers**:
  `HandleChannelCloseOkAsync → FinishCloseAsync → Session.CloseAsync → OnSessionShutdownAsync →
  ConsumerDispatcher.ShutdownAsync → InternalShutdownAsync() returns _worker`. A consumer callback stuck in a handler
  therefore freezes the WHOLE connection (every channel) until it returns. Precise: `k` (close RPC) completes EARLY
  (ChannelShutdownAsync fires before the dispatcher shutdown); CloseAsync then does `WaitForShutdownAsync(token)` =
  `_worker.WaitAsync(token)` — UNBOUNDED when token is None (sync `Dispose()`/`AbortAsync()` pass None). WRONG earlier belief: "CloseAsync with canceled token does not block on a stuck handler".
  Fix pattern: the dispatcher callback must return when the abort budget fires (await processing.WaitAsync(token),
  abandon it), and the processing must use a COPY of `eventArgs.Body` (rented, valid only during the callback).
- **Inline continuation deadlock**: `Channel.CloseAsync` completes via `_worker` completion, which runs continuations
  INLINE in registration order on the worker's thread; the reader loop's continuation is registered on the same
  `_worker` after ours. Code after `await CloseAsync` (and the caller's continuation) runs ahead of the reader loop on
  that thread; any sync wait there (e.g. caller's sync `IChannel.Dispose()`) deadlocks the connection. Intermittent.
  Fix: `await Task.CompletedTask.ConfigureAwait(ForceYielding | ContinueOnCapturedContext)` AFTER the close (in a
  finally). **`ConfigureAwait(ForceYielding)` on the PENDING CloseAsync task does NOT help**: the async builder ignores
  ForceYielding for incomplete tasks and still runs the continuation inline (proven 2026-12-04 by console repro and by
  the action-result regression test failing with it). Unit-test from `Task.Run` (xUnit's SyncContext hides inline runs).
  With token None, `_worker.WaitAsync(None)` returns `_worker` itself → our await registers directly on it.
- `CloseAsync` (channel open) sends close with `CancellationToken.None` bounded by ContinuationTimeout; the caller token
  only bounds the final `WaitForShutdownAsync`. Decompiled 2026-12-04: `k = new ChannelCloseAsyncRpcContinuation(
  ContinuationTimeout, IsOpen ? None : token)`; `_rpcSemaphore.WaitAsync(k.Token)` comes BEFORE `SetCloseReason` -> a
  close queued behind a hung RPC (e.g. basic.cancel) waits up to ContinuationTimeout and can then throw with IsOpen
  STILL true (a sync Dispose after it runs the unbounded abort). Only `Task.WaitAsync(deadline)` really bounds a close;
  see `Consumer/BoundedChannelClose.cs` (abandon + background `DisposeAsync`, never sync Dispose while open).
- Sync `Dispose()` of a CLOSED channel does not abort and does not wait for the dispatcher worker, but waits up to
  5s (`DefaultChannelDisposeTimeout`) on `_serverOriginatedChannelCloseTcs` when the broker initiated the close.
- `BasicCancelAsync` honors the caller token from the start (`_rpcSemaphore.WaitAsync(k.Token)`): a canceled token
  means the basic.cancel is NEVER sent. Send it with the budget token only; bound the WAIT separately.
- `Channel.Dispose()`/`AutorecoveringChannel.Dispose()` on an OPEN channel is sync-over-async abort/close.
  Close first; after any close attempt `IsOpen == false`.
- `AsyncEventingBasicConsumer.UnregisteredAsync` fires for broker `basic.cancel`, our cancel-ok AND every channel
  shutdown (`HandleChannelShutdownAsync` sets `ShutdownReason` then `OnCancelAsync`). Check `ShutdownReason == null`.
- `Quiesce()` only stops ENQUEUEING; deliveries already queued are still run through the callback after close
  (token canceled, acks throw AlreadyClosed → redelivery). `BasicCancelAsync` returns when cancel-ok work is ENQUEUED,
  not processed → after it, up to prefetch deliveries may still be queued and are NOT in any in-flight counter.
- `Connection.CloseAsync` → `OnShutdownAsync` → every session close awaits its dispatcher `_worker` with NO timeout.
- All RPC TCSs use RunContinuationsAsynchronously: code after an RPC await never runs inline on the reader loop.
- Deliveries/cancel/shutdown share one dispatcher queue; callback exceptions go to `OnCallbackExceptionAsync`.
- `ReadOnlyBasicProperties` is parsed into fields (safe to keep after the callback); `Body` is not.

Related: [[dynamic-consumer-shutdown-model]]

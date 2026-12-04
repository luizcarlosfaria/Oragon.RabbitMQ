# Changelog

## [1.10.0] - Unreleased

The theme of this release is the **Attention milestone**: a set of small, composable primitives for on-demand queue consumption — a dynamic queue consumer, application-owned concurrency gates, requeue-to-tail, delivery-count-based retry, graceful shutdown and topology helpers — deliberately shipped as building blocks instead of an opinionated `MapAttentionQueue(...)` API. It accumulates everything since `1.8.0` (the `1.9.0-alpha` tag covered only the first convention-binding commit).

### Added

#### Dynamic Queue Consumer ("Attention Queues")

- `IAmqpDynamicQueueConsumer.ConsumeAsync<T>(DynamicQueueConsumeRequest<T>, CancellationToken)` consumes a queue chosen **at runtime** for a bounded window. Registered as a scoped service by `AddRabbitMQConsumer()`.
- `DynamicQueueConsumeRequest<T>` with combinable stop rules — `MaxMessages`, `MaxDuration`, `IdleTimeout`, `StopAfterInitialQueueLength`, `CancellationToken` (at least one is required) — plus `PrefetchCount`, `MaxLocalConcurrency`, `ShutdownBudget`, and `BeforeStartAsync` / `AfterStopAsync` hooks. `BeforeStartAsync` returns a `DynamicQueueStartDecision` (`Allow` / `Skip` / `Defer(delay)` / `Fail(exception)`).
- `DynamicQueueConsumeResult` reports the outcome: status (`Completed`, `Empty`, `Skipped`, `Deferred`, `QueueMissing`, `MaxMessagesReached`, `MaxDurationReached`, `IdleTimeoutReached`, `InitialQueueLengthReached`, `Interrupted`, `Faulted`), initial/remaining ready counts, ack/nack/reject counters, elapsed time, drain flags and `HasPendingWork`.
- Connection resolution cascade: explicit `Connection` → `ConnectionFactory` → ambient connection of the currently executing handler (via `IAmqpContextAccessor`) → `IConnection` from DI.

#### Application-owned concurrency gates

- `IAmqpConcurrencyGate` / `IAmqpConcurrencyLease` / `AmqpConcurrencyGateRequest`: a generic gate contract for distributed concurrency control. The library ships **no implementation and no DI registration by design** — the application picks the store (Redis, SQL, in-process lock), the key and the lease semantics. Typical usage is inside `BeforeStartAsync`.

#### Flow control results

- `AmqpResults.RequeueToTail()` / `RequeueToTail(queueName)` / `RequeueToTail(configure)`: republishes the current message to the **tail** of the same (or another) queue through a dedicated channel with publisher confirms. Property copying is configurable via `RequeueToTailOptions` and the `AmqpPropertyCopy` flags; the `x-delivery-count` header is always stripped and `UserId` is not copied by default.
- `AmqpResults.LeaveUnsettled()`: leaves the delivery unsettled (no ack/nack/reject) for manual or deferred settlement.
- `AmqpRetryPolicy.ByDeliveryCount(maxAttempts)`: retry policy driven by the `x-delivery-count` header of quorum queues — `Reject(requeue: true)` below the limit, `Nack(requeue: false)` (dead-letter) at the limit.

#### Model binding

- Convention-based binding of AMQP metadata by parameter name and type: `priority` (`byte?`/`int?`/`long?`), `deliveryMode` (`DeliveryModes?`/`byte?`/`int?`/`long?`), `timestamp` (`DateTimeOffset?`/`long?`/`AmqpTimestamp?`), `deliveryCount`/`attempts` (`int?`/`long?`, from `x-delivery-count`), `messageId` (`string`/`Guid?`), `contentType`, `contentEncoding`, `correlationId`, `replyTo`, `expiration`, `type`/`messageType`, `userId`, `appId` and `clusterId` (`string`).
- Type-based binding for message headers (`IDictionary<string, object>` / `IReadOnlyDictionary<string, object>`) and `AmqpTimestamp?`.
- Fail-fast validation at startup: optional AMQP metadata declared with a non-nullable value type throws `InvalidOperationException` when the consumer pipeline is built.
- `[FromAmqpHeader]` is now typed: any parameter type is supported through the new `AmqpHeaders` conversion helper (enums, `byte[]` ↔ UTF-8 string, nullables). A missing header on a non-nullable value type throws; nullable/reference types receive `null`.

#### Lifecycle

- `WithGracefulShutdown(options)` on the consumer descriptor: cooperative shutdown with `CancelContextTokenOnStop`, `WaitForInFlightMessages` and `DrainTimeout` (default 30s). Disabled by default — existing stop behavior is preserved.
- `WhenResultExecutionFail(handler)`: dedicated failure policy for errors thrown while **executing a result** (ack/reply/forward/requeue). Default: `Nack(requeue: false)`.
- `IAmqpContextAccessor` (`AsyncLocal`-based, similar to `IHttpContextAccessor`), registered as a singleton; exposes the current `IAmqpContext` during handler execution.

#### Topology

- `QueueArguments`: fluent builder for queue `x-arguments` — `Quorum()`, `SingleActiveConsumer()`, `WithDeadLetter(exchange, routingKey?)`, `WithMaxPriority(n)`.
- `QueueArgumentDiagnostics.Compare(expected, actual)`: non-destructive diff of queue arguments (tolerates numeric-type and `string`/`byte[]` representation differences).

#### Configuration

- New `WithChannel` / `WithTopology` overloads receiving `IServiceProvider` (`Func<IServiceProvider, IConnection, CancellationToken, Task<IChannel>>` and `Func<IServiceProvider, IChannel, CancellationToken, Task>`). The previous overloads remain available.

#### Documentation & samples

- New documentation site (Next.js 14 + Markdoc + Tailwind CSS) with ~44 pages across 8 sections, covering all new features (`docs/`).
- New executable demo suite `samples/Demos` with 17 cases (own solution, Docker Compose RabbitMQ, `DemoHost` CLI with `list`/`describe`/run) and the `samples/Attention.Primitives` composition sample.

### Changed

- `ReplyResult` and `ForwardResult` now publish through a dedicated channel with **publisher confirms + tracking** enabled.
- All built-in results (`Ack`, `Nack`, `Reject`, `Reply`, `Forward`) now propagate `IAmqpContext.CancellationToken` to the broker operations.
- Handler and settlement (ack/nack/reply/forward) use separate cancellation tokens. The settlement token is bounded only by the shutdown budget (`DrainTimeout`, or 30s by default), giving settlement a grace window after stop.
- `QueueConsumer.DisposeAsync` hardened against `ObjectDisposedException` during connection close/detach.
- Dependency updates: Aspire 13.4.6, Microsoft.Extensions.* 9.0.17 / 10.0.9, OpenTelemetry 1.16.0, Polly 8.7.0, Testcontainers 4.13.0, Microsoft.CodeAnalysis.PublicApiAnalyzers 5.6.0, RabbitMQ.Client.OpenTelemetry 1.0.0-rc.2. `RabbitMQ.Client` stays at 7.2.1.

### Breaking Changes

- **`ConsumerDescriptor.ChannelFactory` and `TopologyInitializer` changed type** — both now take `IServiceProvider` as the first parameter. Since `IConsumerDescriptor` is source-generated from the class, the interface changed accordingly. The fluent `WithChannel(...)` / `WithTopology(...)` overloads without `IServiceProvider` were kept, so typical fluent configuration is unaffected; only code reading/assigning these properties directly (or implementing the interface manually) needs adjustment.
- **Handler parameters of type `DeliveryModes` (non-nullable) are no longer supported** — they now throw `InvalidOperationException` at startup. Use `DeliveryModes?` instead (optional AMQP metadata requires nullable types).
- **`ReplyResult` no longer publishes with `mandatory: true`** — replies are published with `mandatory: false` on a confirming channel. Delivery to the broker is guaranteed by publisher confirms; routing the reply to the `replyTo` queue is the requester's responsibility (an unroutable reply is no longer surfaced as an error).

#### Breaking changes since 1.10.0-alpha

These changes affect only code written against the `1.10.0-alpha` packages of the dynamic queue consumer.

- **`InFlightDrainTimeout` was removed and replaced by `ShutdownBudget`** (default 30s, must be greater than zero): a single budget split in two: the drain (the budget minus a close reserve) bounds `BasicCancel` and the in-flight wait, and the close reserve (20% of the budget, at least 1s, at most half of it) bounds the channel close.
- New computed members: `DynamicQueueConsumeRequest<T>.MaxCycleDuration` (`MaxDuration + ShutdownBudget`; use it as the base for the TTL of external lease/lock gates, plus slack; the real guarantee is that `ConsumeAsync` returns, not counting `AfterStopAsync`, within `max(MaxDuration, setup) + ShutdownBudget`) and `DynamicQueueConsumeResult.HasPendingWork` (the "needs more attention" signal; the exact rule is in the XML docs).
- **The token passed to `ConsumeAsync` is a graceful stop request**: the consumer stops accepting messages, the message in progress finishes and is acked, and the status remains `Interrupted`.
- **Stop rules no longer cancel the handler** (`MaxMessages`, `MaxDuration`, `IdleTimeout`, `StopAfterInitialQueueLength`, external token). The handler/`IAmqpContext` token is canceled only when `ShutdownBudget` is exhausted.
- **`IdleTimeout` now means idle time since the last processed message**: it counts from the end of the processing (handler plus settlement), does not run while a message is in progress and, before the first message, counts from `BasicConsume`.
- **Deliveries received after the stop are no longer individually `BasicNack`ed**: they stay unacknowledged and the channel close returns all of them in bulk. They are not counted in `MessagesReceived`.
- **An exhausted drain still closes the channel**: the broker returns the unacked deliveries (order preserved), the stuck handler is abandoned, its late ack fails and the message is redelivered (at-least-once). The background cleanup that kept the channel open no longer exists.
- `RemainingReadyCount` is now counted after the channel close, on a new channel (missing queue: `0`; failure or exhausted budget: `null`).
- `BrokerCanceledConsumer` is `true` only when the broker actually cancels the consumer (queue deleted, policy). **Any** channel shutdown, including reply code 200 (normal close of the connection by its owner), interrupts the cycle as `Interrupted`.
- The default channel (no `ChannelFactory`) is created with `consumerDispatchConcurrency = MaxLocalConcurrency`; previously it was 1 and `MaxLocalConcurrency` did not parallelize anything. With a custom `ChannelFactory` this is the factory owner's responsibility.
- The effective prefetch is clamped to `[1, MaxMessages]`.
- Status mapping: only a broker `404` becomes `QueueMissing`. `AlreadyClosedException` or cancellation becomes `Interrupted`; any other failure (for example `403` on an exclusive queue) becomes `Faulted`; `HasPendingWork` stays `true` whenever the remaining count is unknown or positive (always the case for setup failures such as a `403`, which never reach the count). Failing to obtain the connection or the channel is now returned as a result (`Faulted`/`Interrupted`) instead of being thrown.
- If the broker does not confirm the channel close within the close reserve, the close is abandoned in the background and `ConsumeAsync` returns; the broker returns the deliveries when it processes the close or detects the lost connection (heartbeat). A lease TTL that must cover that case needs the heartbeat timeout as extra slack. `DynamicQueueConsumeResult` has no flag for an abandoned close.
- The handler runs inline on the consumer callback. A handler that blocks before its first `await` (`.Result`, `Thread.Sleep`, synchronous I/O) cannot be abandoned by the budget and can freeze the connection.
- `context.Request.Body` is a pooled copy valid only until the end of the processing (handler plus settlement); copy it if it must outlive the handler.
- `AfterStopAsync` runs exactly once, after the channel close (confirmed or abandoned), always with `CancellationToken.None`, including when the connection or channel could not be obtained. A hook that hangs holds the return of `ConsumeAsync`, and exceptions thrown by the hook propagate to the caller.

#### Behavior changes in `MapQueue` shutdown (`QueueConsumer` / `ConsumerServer`)

- Deliveries already received by the client and not yet handed to the handler no longer run after the stop (from the start of the stop, or from the end of the drain when `WaitForInFlightMessages` is set). They are not settled and return to the queue when the channel closes.
- A stuck handler is abandoned when the shutdown budget expires: it keeps running in the background, its settlement fails on the closed channel and the broker redelivers the message (at-least-once). `DisposeAsync` is no longer held forever.
- New default shutdown budget of 30 seconds even without `WithGracefulShutdown` (with it, the budget is `DrainTimeout`). It bounds `BasicCancel`, the wait of `StopAsync` for handlers and, through a separate close reserve, the channel close.
- `StopAsync` **always** waits for the handlers already admitted, up to the budget or the host shutdown timeout. The wait cannot live in `DisposeAsync`: the DI container disposes the connection and singletons before `ConsumerServer` (Microsoft DI disposes in reverse order of resolution). `DisposeAsync` only cancels the handler token, cancels the abort and closes the channel.
- Handler and settlement use separate tokens. The handler token is canceled by the stop (with `CancelContextTokenOnStop`), by the dispose and by the budget; the settlement (ack/nack/reply/forward) uses only the budget token, so a handler that finishes within the budget acks normally, even during the dispose. After the budget expires nothing is settled: no failure policy runs and `Forward`/`Reply` do not publish; the message returns to the queue on channel close.
- The `basic.cancel` is sent even when the host token is already canceled; the host token only limits the wait.
- `CancelContextTokenOnStop` closes the admission immediately, which turns off the exact drain of the dispatcher buffer.
- A `QueueConsumer` cannot be restarted after the stop (`InvalidOperationException`).
- The channel close is bounded by a close reserve: 20% of the budget, at least 1s and at most half of it. In `MapQueue` the reserve is added to `DrainTimeout`. If the broker does not confirm the close in time, it is abandoned in the background; the broker returns the deliveries when it processes the close or detects the lost connection (heartbeat). A `DrainTimeout` above `int.MaxValue` ms is clamped.
- An `AggregateException` with a single inner `OperationCanceledException` (a synchronous handler calling `.Wait()`) counts as shutdown cancellation.
- Exact drain: with `WaitForInFlightMessages`, the stop processes every delivery dispatched before the cancel, including those in the client's internal queue (it could previously complete early). The stop can take up to `DrainTimeout`.
- `ConsumerServer` stops consumers in parallel (`Task.WhenAll`), so `DrainTimeout` values no longer add up. A failure does not interrupt the stop of the others; several failures become an `AggregateException`.
- The channel close in `DisposeAsync` is asynchronous and bounded by the close reserve; the wait for handlers is done by `StopAsync`.
- `StopAsync` no longer throws `OperationCanceledException` when the host token or the budget cancels the `BasicCancel`, in any mode.
- Hot path: the body is copied to an `ArrayPool` buffer and is valid only until the end of the processing (handler plus settlement); do not keep `Request.Body` after the handler returns. Async handlers start inline on the dispatcher thread and synchronous handlers go to the thread pool. Caveat: an async handler that blocks before its first `await` cannot be abandoned by the budget and can freeze the connection at shutdown. This applies to `MapQueue` and to the dynamic consumer.
- Hot-path cost measured with BenchmarkDotNet against a real RabbitMQ (net10.0, async NoOp handler, baseline and new code run back to back): `MapQueue` throughput (1000/5000 messages, Small/Medium/Large, prefetch 1/50/100) shows no regression. 17 of 18 cases are within the measurement error; the largest slowdown is +2.6% (within error) and the only case outside the error margin is 5.5% faster. Allocation grows by a fixed ~180 B per message regardless of body size (one `BasicDeliverEventArgs` copy pointing at the pooled body and the separate settlement context): +0.5% for Large, +2.6% for Medium and +13% for Small bodies. The pooled body copy itself adds no allocation.
- New log events: `QueueConsumer` 16 (Debug, delivery not admitted), 17 (Warning, handler abandoned), 18 (Warning, closing the channel with handlers still running: budget or host timeout expired), 19 (Warning, channel close failure), 21 (Information, consumer cancel skipped because the channel or connection is already closed), 22 (Warning, channel close abandoned in the background); `ConsumerServer` 3 (Error, consumer failed to stop).
- A handler canceled by the consumer itself (`CancelContextTokenOnStop`, stop/dispose or exhausted shutdown budget) that throws `OperationCanceledException` is no longer routed to `WhenProcessFail`: the message is left unsettled and returns to the queue on channel close (no dead-lettering or discard). An `OperationCanceledException` from user code with the consumer token intact still goes to `WhenProcessFail`.
- An `Ack`, `Reply` or `Forward` canceled by the consumer token during shutdown no longer runs `WhenResultExecutionFail`.
- `IAmqpContext.CancellationToken` is now also canceled when the shutdown budget expires, even without `CancelContextTokenOnStop`.
- New log event: `QueueConsumer` 20 (Information, processing canceled by the consumer shutdown).
- For tests that mock `IChannel` with `WaitForInFlightMessages`: simulate the cancel-ok (`UnregisteredAsync`), otherwise the stop waits for the whole `DrainTimeout`.

### Fixes

- `Forward`, `Reply` and `RequeueToTail` results now force a yield after closing their temporary channel, avoiding a deadlock of the RabbitMQ.Client 7.x reader loop.

[1.10.0]: https://github.com/luizcarlosfaria/Oragon.RabbitMQ/compare/1.8.0...release/1.10

## Version 1.0 Milestones

- [x] Migrate Demo to Library Project
- [x] Core: Queue Consumer
- [x] Core: Rpc Queue Consumer
- [x] Core: Support Keyed Services
- [x] Core: Support of new design of RabbitMQ.Client
- [x] Create Samples
- [x] Review All SuppressMessageAttribute
- [x] Create Docs
- [x] Benchmarks
- [x] Automate Badges
- [x] Add SonarCloud
- [x] Code Coverage > 80%
- [X] Add CI/CD
- [x] Add Unit Tests
- [x] Add Integrated Tests with TestContainers
- [x] Test CI/CD Flow: MyGet Alpha Packages with Symbols
- [x] Test CI/CD Flow: MyGet Packages without Symbols
- [x] Test CI/CD Flow: Nuget Packages without Symbols
- [x] Change original behavior based on lambda expressions to dynamic delegate.

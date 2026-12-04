---
title: Error handling
nextjs:
  metadata:
    title: Error handling
    description: Configure serialization, processing, and result execution failures.
---

Failures are handled at three different points. Configure each point explicitly when defaults are not enough. {% .lead %}

---

## Serialization failure

If deserialization fails, the default result is `Reject(false)`.

```csharp
.WhenSerializationFail((context, exception) => AmqpResults.Reject(false))
```

## Handler failure

If the handler throws, the default result is `Nack(false)`.

```csharp
.WhenProcessFail((context, exception) => AmqpResults.Nack(false))
```

### Cancellation caused by shutdown

If the handler is canceled by the consumer itself (`CancelContextTokenOnStop`, stop, dispose, or an exhausted shutdown budget) and throws `OperationCanceledException`, the message is **not** settled and returns to the queue when the channel closes. It does not go through `WhenProcessFail`, so it is neither dead-lettered nor discarded. An `AggregateException` with a single inner `OperationCanceledException` (a synchronous handler calling `.Wait()`) counts as shutdown cancellation. An `OperationCanceledException` raised by user code while the consumer token is intact is still a normal failure and goes to `WhenProcessFail`.

After the shutdown budget expires nothing is settled: no failure policy (`WhenProcessFail`, `WhenResultExecutionFail`) runs, and `Forward`/`Reply` do not publish. The message returns to the queue when the channel closes. A handler that finishes within the budget settles normally, even during the dispose.

## Result execution failure

If an `IAmqpResult` fails while ACKing, publishing, replying, or forwarding, the default fallback is `Nack(false)`.

```csharp
.WhenResultExecutionFail((context, exception) => AmqpResults.Nack(false))
```

An `Ack`, `Reply`, or `Forward` canceled by the consumer token during shutdown does not run `WhenResultExecutionFail`; the delivery is left unsettled and returns to the queue.

If the fallback also fails, the consumer attempts a final `BasicNackAsync` when it has enough context.

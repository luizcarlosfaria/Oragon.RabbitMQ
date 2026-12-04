# Attention primitives sample

This sample shows the intended composition model for the attention milestone.
It does not introduce `MapAttentionQueue(...)` and does not depend on Redis.
If the application needs Redis, SQL, etc., it resolves its own provider from
`IServiceProvider` inside hooks or gates.

```csharp
using Oragon.RabbitMQ;
using Oragon.RabbitMQ.Consumer.Actions;
using Oragon.RabbitMQ.Consumer.DynamicQueues;

builder.Services.AddRabbitMQConsumer();

app.MapQueue(
        "attention.channel",
        async (
            AttentionRequest attention,
            IAmqpDynamicQueueConsumer dynamicConsumer,
            IServiceProvider services,
            CancellationToken cancellationToken) =>
        {
            TimeSpan shutdownBudget = TimeSpan.FromSeconds(30);
            var gate = services.GetService<IAmqpConcurrencyGate>();
            IAmqpConcurrencyLease lease = null;

            if (gate != null)
            {
                lease = await gate.TryAcquireAsync(
                    new AmqpConcurrencyGateRequest(
                        Key: $"attention:{attention.Type}:{attention.ChannelId}",
                        // Lease TTL = MaxDuration + ShutdownBudget (MaxCycleDuration) + safety slack,
                        // so it outlives the channel close that returns unacked deliveries
                        // (add the heartbeat timeout if an abandoned close must be covered).
                        LeaseTime: attention.MaxDuration + shutdownBudget + TimeSpan.FromSeconds(15),
                        Metadata: new Dictionary<string, object>
                        {
                            ["channelId"] = attention.ChannelId,
                            ["type"] = attention.Type,
                        }),
                    cancellationToken);

                if (!lease.Acquired)
                {
                    return AmqpResults.Ack();
                }
            }

            await using (lease)
            {
                DynamicQueueConsumeResult result = await dynamicConsumer.ConsumeAsync(
                    new DynamicQueueConsumeRequest<WorkMessage>
                    {
                        QueueName = attention.WorkQueueName,
                        MaxMessages = attention.MaxMessages,
                        MaxDuration = attention.MaxDuration,
                        IdleTimeout = attention.IdleTimeout,
                        StopAfterInitialQueueLength = attention.StopAfterInitialQueueLength,
                        PrefetchCount = 10,
                        MaxLocalConcurrency = 4,
                        ShutdownBudget = shutdownBudget,
                        Metadata = new Dictionary<string, object>
                        {
                            ["attentionId"] = attention.AttentionId,
                            ["channelId"] = attention.ChannelId,
                        },
                        BeforeStartAsync = (context, ct) =>
                        {
                            // Resolve application services here when needed.
                            // The library does not own Redis, lock keys, or domain lifecycle.
                            return ValueTask.FromResult(DynamicQueueStartDecision.Allow());
                        },
                        AfterStopAsync = (context, ct) =>
                        {
                            // Persist metrics/result if the application wants to.
                            return ValueTask.CompletedTask;
                        },
                        OnMessageAsync = async (message, context) =>
                        {
                            var processor = context.Services.GetRequiredService<WorkProcessor>();
                            await processor.ProcessAsync(message, context.CancellationToken);
                            return DynamicQueueMessageResult.Ack();
                        },
                    },
                    cancellationToken);

                if (result.Status == DynamicQueueConsumeStatus.Faulted)
                {
                    return AmqpResults.Nack(false);
                }

                // HasPendingWork: the queue may still have work (backlog, deliveries returned by
                // the channel close, interrupted or deferred cycle). Requeue the attention signal.
                return result.HasPendingWork
                    ? AmqpResults.Compose(AmqpResults.RequeueToTail(), AmqpResults.Ack())
                    : AmqpResults.Ack();
            }
        })
    .WithGracefulShutdown(options =>
    {
        options.CancelContextTokenOnStop = true;
        options.WaitForInFlightMessages = true;
        options.DrainTimeout = TimeSpan.FromSeconds(30);
    })
    .WithTopology(async (services, channel, cancellationToken) =>
    {
        await channel.QueueDeclareAsync(
            queue: "attention.channel",
            durable: true,
            exclusive: false,
            autoDelete: false,
            arguments: QueueArguments
                .Quorum()
                .WithDeadLetter("attention.dlx", "attention.failed"),
            cancellationToken: cancellationToken);
    });
```

The stop rules are independent. A request may use only one of them or combine
several; the dynamic consumer stops at the first reached rule:

- `MaxMessages`
- `MaxDuration`
- `IdleTimeout`
- `StopAfterInitialQueueLength`
- external cancellation token (a graceful stop request; the status is `Interrupted`)

Stop rules never cancel a handler: the message in progress finishes and is acked.
The handler token is canceled only when the drain part of `ShutdownBudget` (default 30s) is exhausted;
the last 20% (at least 1s, at most half) is a reserve for the channel close, which is abandoned in the
background if the broker does not confirm it. Any channel shutdown (even code 200) interrupts the cycle;
only a broker 404 is `QueueMissing`. Handlers run inline: do not block before the first `await`, and
do not keep `Request.Body` after the handler returns (pooled buffer).
Deliveries received after the stop are left unacknowledged and the channel close
returns them to the queue (they appear as ready/unacked in the broker, not as nacks).
`IdleTimeout` is the idle time since the last processed message.

`IAmqpConcurrencyGate` is intentionally generic. The application chooses the key
format, storage technology, failure policy, and lease semantics.

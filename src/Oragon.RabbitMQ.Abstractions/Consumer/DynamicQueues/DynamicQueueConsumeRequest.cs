// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using Oragon.RabbitMQ.Consumer.Actions;
using RabbitMQ.Client;

namespace Oragon.RabbitMQ.Consumer.DynamicQueues;

/// <summary>
/// Request used by <see cref="IAmqpDynamicQueueConsumer"/>.
/// </summary>
/// <typeparam name="T">Message body type.</typeparam>
public sealed class DynamicQueueConsumeRequest<T>
{
    /// <summary>
    /// Gets the queue name to consume.
    /// </summary>
    public required string QueueName { get; init; }

    /// <summary>
    /// Gets the explicit connection to use. When absent, the current AMQP context connection is used when available.
    /// </summary>
    public IConnection Connection { get; init; }

    /// <summary>
    /// Gets an optional connection factory used when <see cref="Connection"/> is not provided.
    /// </summary>
    public Func<IServiceProvider, CancellationToken, ValueTask<IConnection>> ConnectionFactory { get; init; }

    /// <summary>
    /// Gets an optional channel factory.
    /// </summary>
    /// <remarks>
    /// A channel produced by this factory is used as-is: its consumer dispatch concurrency, publisher confirms
    /// and any other channel option are the factory owner's responsibility (see <see cref="MaxLocalConcurrency"/>).
    /// The consumer closes and disposes the channel when the cycle ends.
    /// </remarks>
    public Func<IServiceProvider, IConnection, CancellationToken, ValueTask<IChannel>> ChannelFactory { get; init; }

    /// <summary>
    /// Gets the prefetch count.
    /// </summary>
    /// <remarks>
    /// When <see cref="MaxMessages"/> is set, the effective prefetch is clamped to <c>[1, MaxMessages]</c>:
    /// a larger prefetch is unreachable within the cycle and only increases the number of unacknowledged
    /// deliveries that the channel close has to return to the queue.
    /// </remarks>
    public ushort PrefetchCount { get; init; } = 1;

    /// <summary>
    /// Gets the maximum number of messages to process.
    /// </summary>
    /// <remarks>
    /// The stop is requested after the last admitted message is settled. Messages already in progress are
    /// never canceled by this rule; deliveries received after the limit are left unacknowledged and are returned
    /// to the queue by the channel close.
    /// </remarks>
    public int? MaxMessages { get; init; }

    /// <summary>
    /// Gets the maximum total duration, measured from the start of the consumption call.
    /// </summary>
    /// <remarks>
    /// Reaching this duration requests a graceful stop: no new message is admitted and the messages in progress
    /// are given the drain part of <see cref="ShutdownBudget"/> to finish and settle. See <see cref="MaxCycleDuration"/>.
    /// </remarks>
    public TimeSpan? MaxDuration { get; init; }

    /// <summary>
    /// Gets the maximum idle time since the last processed message.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The clock counts from the END of the processing (handler + settlement) of the last message, never from the
    /// reception of the delivery.
    /// </para>
    /// <para>
    /// While there is a message in processing (in-flight greater than zero), the idle clock does not run. With
    /// <see cref="MaxLocalConcurrency"/> greater than 1, the clock only starts when the LAST message in progress
    /// finishes (in-flight returns to zero).
    /// </para>
    /// <para>
    /// Before the first message, it counts from the moment the consumer is registered (<c>BasicConsumeAsync</c>),
    /// which covers a queue that drained between the passive declare and the consume.
    /// </para>
    /// <para>
    /// Deliveries received after the stop, which are left unacknowledged, do not count as processed and do not
    /// re-arm the timer.
    /// </para>
    /// </remarks>
    public TimeSpan? IdleTimeout { get; init; }

    /// <summary>
    /// Gets a value indicating whether the consumer stops after processing the initial ready count.
    /// </summary>
    public bool StopAfterInitialQueueLength { get; init; }

    /// <summary>
    /// Gets the maximum local message concurrency.
    /// </summary>
    /// <remarks>
    /// When the consumer creates its own channel (no <see cref="ChannelFactory"/>), the channel is created with
    /// <c>consumerDispatchConcurrency</c> equal to this value, so messages are actually processed in parallel.
    /// When <see cref="ChannelFactory"/> is provided, the channel's dispatch concurrency is the factory owner's
    /// responsibility: a channel created with dispatch concurrency 1 processes one message at a time regardless of
    /// this value, and this value then acts only as an upper bound.
    /// </remarks>
    public ushort MaxLocalConcurrency { get; init; } = 1;

    /// <summary>
    /// Gets the single time budget for the graceful shutdown of a cycle. Defaults to 30 seconds.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The budget starts when the stop is requested (any stop rule, broker cancellation, channel shutdown or the
    /// caller's cancellation token) and bounds, together, the consumer cancellation, the wait for in-flight messages,
    /// the channel close and the count of the remaining messages. It is split in two parts:
    /// </para>
    /// <list type="bullet">
    /// <item><description>the DRAIN part, the budget minus the close reserve: messages in progress keep running and
    /// settling; only when it is exhausted is the <see cref="IAmqpContext.CancellationToken"/> of the handler (and of
    /// the settlement) canceled and the processing abandoned;</description></item>
    /// <item><description>the CLOSE RESERVE, the last 20% of the budget (at least 1 second, at most half of the
    /// budget): bounds the channel close. If the broker has not confirmed the close by the end of the budget, the close
    /// is abandoned in the background and the cycle returns anyway.</description></item>
    /// </list>
    /// <para>
    /// When the drain part is exhausted while messages are still in progress, the channel is closed anyway: the broker
    /// returns every unacknowledged delivery to the queue (preserving order), and the late settlement of the stuck
    /// handler fails, so the message is redelivered (at-least-once).
    /// </para>
    /// </remarks>
    public TimeSpan ShutdownBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Gets the upper bound of a cycle that has <see cref="MaxDuration"/>: <c>MaxDuration + ShutdownBudget</c>.
    /// Returns <see langword="null"/> when <see cref="MaxDuration"/> is not set.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Guarantee: the consumption (from the call to <c>ConsumeAsync</c> until the channel close is confirmed or
    /// abandoned) does not wait longer than this value, plus scheduling latency, as long as the setup (connection,
    /// channel, passive declare, <see cref="BeforeStartAsync"/>, basic.consume) fits in <see cref="MaxDuration"/>; a
    /// longer setup is added to it. The <see cref="AfterStopAsync"/> hook runs after this bound and is not included.
    /// </para>
    /// <para>
    /// Use this value as the base for the TTL of any external lease or distributed lock that protects the queue
    /// (for example a per-queue ordering lock), adding a safety slack. The lease must remain valid until the
    /// channel close has returned the unacknowledged deliveries; otherwise another worker may start consuming
    /// while older messages are still unacknowledged and per-queue ordering is lost. When the broker does not confirm
    /// the close within the budget (unresponsive broker or network), the close is abandoned and the broker returns
    /// the deliveries only when it processes the close or detects the connection loss (heartbeat timeout): a lease
    /// TTL that must also cover that case needs the heartbeat timeout as additional slack.
    /// </para>
    /// </remarks>
    public TimeSpan? MaxCycleDuration => this.MaxDuration + this.ShutdownBudget;

    /// <summary>
    /// Gets optional metadata passed to extension hooks.
    /// </summary>
    public IReadOnlyDictionary<string, object> Metadata { get; init; }

    /// <summary>
    /// Gets a hook executed before the dynamic consumer starts consuming messages.
    /// </summary>
    public Func<DynamicQueueStartContext, CancellationToken, ValueTask<DynamicQueueStartDecision>> BeforeStartAsync { get; init; }

    /// <summary>
    /// Gets a hook executed after the dynamic consumer stops.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The hook runs exactly once per call, after the consumption channel has been closed (that is, after the
    /// broker has taken back every unacknowledged delivery), which makes it the right place to release an external
    /// lease.
    /// </para>
    /// <para>
    /// The hook always receives <see cref="CancellationToken.None"/>, on every path, including a graceful stop
    /// requested through the caller's cancellation token: it is meant to run to completion. Consequently a hook
    /// that hangs also holds the return of the consumption call; bound any potentially slow work inside the hook
    /// with your own timeout.
    /// </para>
    /// </remarks>
    public Func<DynamicQueueStopContext, CancellationToken, ValueTask> AfterStopAsync { get; init; }

    /// <summary>
    /// Gets the message handler.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The handler is started inline on the consumer callback. When the drain part of <see cref="ShutdownBudget"/> is
    /// exhausted, a handler that is awaiting something is abandoned (the callback returns, the channel closes and the
    /// message is redelivered). A handler that BLOCKS SYNCHRONOUSLY before its first pending await (for example a
    /// <c>Thread.Sleep</c>, <c>.Wait()</c> or <c>.Result</c> at the top) cannot be abandoned: it holds the consumer
    /// callback, the channel close and, with it, every channel of the connection until it returns. Run blocking code
    /// after an <c>await Task.Yield()</c> or inside <c>Task.Run</c>.
    /// </para>
    /// <para>
    /// <c>context.Request.Body</c> is a pooled copy, valid until the processing (handler and settlement) ends: do not
    /// keep a reference to it (or to the <see cref="ReadOnlyMemory{T}"/>) after the returned task completes; copy it
    /// with <c>ToArray()</c> if it must outlive the handler.
    /// </para>
    /// </remarks>
    public required Func<T, IAmqpContext, Task<IAmqpResult>> OnMessageAsync { get; init; }
}

// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Oragon.RabbitMQ.Consumer.Actions;
using Oragon.RabbitMQ.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Oragon.RabbitMQ.Consumer.DynamicQueues;

/// <summary>
/// Default implementation of <see cref="IAmqpDynamicQueueConsumer"/>.
/// </summary>
/// <remarks>
/// <para>
/// Shutdown model: stopping and aborting are two different things. Every stop rule (<c>MaxMessages</c>,
/// <c>StopAfterInitialQueueLength</c>, <c>MaxDuration</c>, <c>IdleTimeout</c>, broker cancellation, abnormal channel
/// shutdown and the caller's cancellation token) only requests a graceful stop: no new delivery is admitted, the
/// consumer is canceled and the messages in progress are allowed to finish and settle. Only when the drain part of
/// the single <c>ShutdownBudget</c> is exhausted is the handler/settlement token canceled and the channel closed
/// anyway; the rest of the budget (the close reserve) bounds the channel close itself.
/// </para>
/// <para>
/// Any channel shutdown (including a clean close of a shared connection by its owner) stops the cycle as
/// <see cref="DynamicQueueConsumeStatus.Interrupted"/>.
/// </para>
/// <para>
/// Handlers start inline on the consumer callback and can be abandoned from their first pending await on; a handler
/// that blocks synchronously before yielding cannot be abandoned (see <c>OnMessageAsync</c>). The delivery body is a
/// pooled copy, valid until the processing (handler and settlement) ends.
/// </para>
/// <para>
/// Deliveries received after the stop are left unacknowledged on purpose: the channel close returns all of them to
/// the queue in a single broker-side operation, preserving order.
/// </para>
/// </remarks>
public sealed class DynamicQueueConsumer : IAmqpDynamicQueueConsumer
{
    private const ushort AmqpNotFound = 404;

    // CancellationTokenSource.CancelAfter rejects delays above ~49 days; longer rules are clamped (never reached in practice).
    private static readonly TimeSpan s_maxTimerDelay = BoundedChannelClose.MaxTimerDelay;

    private static readonly IReadOnlyDictionary<string, object> s_emptyMetadata =
        new Dictionary<string, object>();

    private readonly IServiceProvider serviceProvider;
    private readonly IAmqpContextAccessor contextAccessor;

    /// <summary>
    /// Initializes a new instance of the <see cref="DynamicQueueConsumer"/> class.
    /// </summary>
    /// <param name="serviceProvider">Service provider.</param>
    /// <param name="contextAccessor">AMQP context accessor.</param>
    public DynamicQueueConsumer(IServiceProvider serviceProvider, IAmqpContextAccessor contextAccessor)
    {
        this.serviceProvider = serviceProvider;
        this.contextAccessor = contextAccessor;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Canceling <paramref name="cancellationToken"/> after the consumer is registered requests a GRACEFUL stop
    /// (the result status is <see cref="DynamicQueueConsumeStatus.Interrupted"/>): it does not cancel the handlers in
    /// progress nor their settlement. Before the consumer is registered it cancels the setup operations directly.
    /// </remarks>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Dynamic consumer reports unexpected failures as a faulted consumption result.")]
    public async Task<DynamicQueueConsumeResult> ConsumeAsync<T>(
        DynamicQueueConsumeRequest<T> request,
        CancellationToken cancellationToken)
    {
        ValidateRequest(request, cancellationToken);

        IReadOnlyDictionary<string, object> metadata = request.Metadata ?? s_emptyMetadata;
        var stopwatch = Stopwatch.StartNew();

        ConsumptionChannel consumptionChannel = null;
        DynamicQueueConsumeResult result;

        try
        {
            // Inside the result mapping: a connection or channel that cannot be obtained is reported as a result (and
            // AfterStopAsync still runs exactly once), never thrown at the caller.
            IConnection connection = await this.ResolveConnectionAsync(request, cancellationToken).ConfigureAwait(true);
            IChannel channel = await this.CreateChannelAsync(request, connection, cancellationToken).ConfigureAwait(true);
            consumptionChannel = new ConsumptionChannel(channel, request.ShutdownBudget);

            result = await this.RunCycleAsync(request, connection, consumptionChannel, metadata, stopwatch, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == AmqpNotFound)
        {
            // Only a 404 (queue.declare passive, or the queue deleted before basic.consume) means the queue is gone.
            result = BuildFailureResult(request.QueueName, DynamicQueueConsumeStatus.QueueMissing, stopwatch.Elapsed, exception);
        }
        catch (Exception exception) when ((exception is OperationCanceledException && cancellationToken.IsCancellationRequested) || exception is AlreadyClosedException)
        {
            // The caller's cancellation, or a channel/connection that was closed under the setup.
            result = BuildFailureResult(request.QueueName, DynamicQueueConsumeStatus.Interrupted, stopwatch.Elapsed, exception);
        }
        catch (Exception exception)
        {
            // Includes every other channel error (403 exclusive/access refused, 406, ...): the backlog is still there.
            result = BuildFailureResult(request.QueueName, DynamicQueueConsumeStatus.Faulted, stopwatch.Elapsed, exception);
        }
        finally
        {
            if (consumptionChannel != null)
            {
                // No-op when the cycle already closed the channel (it must close BEFORE counting the remaining messages).
                _ = await consumptionChannel.CloseAsync().ConfigureAwait(true);
                consumptionChannel.Dispose();
            }
        }

        // Invoked exactly once, outside the result-mapping try/catch, and only after the channel is closed: a hook
        // that releases an external lease must not do it while the broker still holds unacknowledged deliveries.
        // Always CancellationToken.None: the hook runs to completion even when the caller requested the stop.
        // Never hand control back to user code (hook, caller continuation) on a RabbitMQ.Client internal thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
        await this.InvokeAfterStopAsync(request, metadata, result, CancellationToken.None).ConfigureAwait(true);
        return result;
    }

    private static DynamicQueueConsumeResult BuildFailureResult(string queueName, DynamicQueueConsumeStatus status, TimeSpan elapsed, Exception exception)
    {
        return new DynamicQueueConsumeResult
        {
            Status = status,
            QueueName = queueName,
            Elapsed = elapsed,
            Exception = exception,
        };
    }

    private static void ValidateRequest<T>(DynamicQueueConsumeRequest<T> request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.QueueName);
        ArgumentNullException.ThrowIfNull(request.OnMessageAsync);

        if (request.PrefetchCount == 0) throw new ArgumentOutOfRangeException(nameof(request), "PrefetchCount must be greater than zero.");
        if (request.MaxLocalConcurrency == 0) throw new ArgumentOutOfRangeException(nameof(request), "MaxLocalConcurrency must be greater than zero.");
        if (request.MaxMessages.HasValue && request.MaxMessages <= 0) throw new ArgumentOutOfRangeException(nameof(request), "MaxMessages must be greater than zero.");
        if (request.MaxDuration.HasValue && request.MaxDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(request), "MaxDuration must be greater than zero.");
        if (request.IdleTimeout.HasValue && request.IdleTimeout <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(request), "IdleTimeout must be greater than zero.");
        if (request.ShutdownBudget <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(request), "ShutdownBudget must be greater than zero.");

        bool hasStopRule = request.MaxMessages.HasValue
            || request.MaxDuration.HasValue
            || request.IdleTimeout.HasValue
            || request.StopAfterInitialQueueLength
            || cancellationToken.CanBeCanceled;

        if (!hasStopRule)
        {
            throw new InvalidOperationException("Dynamic queue consumption requires at least one effective stop rule.");
        }
    }

    private async ValueTask<IConnection> ResolveConnectionAsync<T>(DynamicQueueConsumeRequest<T> request, CancellationToken cancellationToken)
    {
        if (request.Connection != null)
        {
            return request.Connection;
        }

        if (request.ConnectionFactory != null)
        {
            return await request.ConnectionFactory(this.serviceProvider, cancellationToken).ConfigureAwait(true);
        }

        if (this.contextAccessor.Current?.Connection != null)
        {
            return this.contextAccessor.Current.Connection;
        }

        return this.serviceProvider.GetRequiredService<IConnection>();
    }

    private async ValueTask<IChannel> CreateChannelAsync<T>(
        DynamicQueueConsumeRequest<T> request,
        IConnection connection,
        CancellationToken cancellationToken)
    {
        if (request.ChannelFactory != null)
        {
            // The factory owns every channel option, including the dispatch concurrency.
            return await request.ChannelFactory(this.serviceProvider, connection, cancellationToken).ConfigureAwait(true);
        }

        // Without consumerDispatchConcurrency the client dispatches one delivery at a time and
        // MaxLocalConcurrency > 1 would never parallelize anything.
        return await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false,
                publisherConfirmationTrackingEnabled: false,
                outstandingPublisherConfirmationsRateLimiter: null,
                consumerDispatchConcurrency: request.MaxLocalConcurrency),
            cancellationToken).ConfigureAwait(true);
    }

    private async Task<DynamicQueueConsumeResult> RunCycleAsync<T>(
        DynamicQueueConsumeRequest<T> request,
        IConnection connection,
        ConsumptionChannel consumptionChannel,
        IReadOnlyDictionary<string, object> metadata,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        IChannel channel = consumptionChannel.Channel;

        QueueDeclareOk queueDeclare = await channel.QueueDeclarePassiveAsync(request.QueueName, cancellationToken).ConfigureAwait(true);
        long initialReadyCount = queueDeclare.MessageCount;

        DynamicQueueStartDecision startDecision = request.BeforeStartAsync == null
            ? DynamicQueueStartDecision.Allow()
            : await request.BeforeStartAsync(
                new DynamicQueueStartContext(request.QueueName, initialReadyCount, this.serviceProvider, metadata),
                cancellationToken).ConfigureAwait(true);

        if (startDecision.Type != DynamicQueueStartDecisionType.Allow)
        {
            return BuildStartDecisionResult(request.QueueName, initialReadyCount, stopwatch.Elapsed, startDecision);
        }

        if (initialReadyCount == 0 && request.StopAfterInitialQueueLength)
        {
            return new DynamicQueueConsumeResult
            {
                Status = DynamicQueueConsumeStatus.Empty,
                QueueName = request.QueueName,
                InitialReadyCount = initialReadyCount,
                RemainingReadyCount = 0,
                Elapsed = stopwatch.Elapsed,
            };
        }

        return await this.ConsumeInternalAsync(request, consumptionChannel, connection, initialReadyCount, stopwatch, cancellationToken).ConfigureAwait(true);
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Dynamic consumer converts handler failures into a faulted result; shutdown steps are best-effort and bounded by the shutdown budget.")]
    [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The local concurrency SemaphoreSlim is intentionally not disposed: callbacks may still touch it after a timed-out drain, and it never materializes a wait handle.")]
    private async Task<DynamicQueueConsumeResult> ConsumeInternalAsync<T>(
        DynamicQueueConsumeRequest<T> request,
        ConsumptionChannel consumptionChannel,
        IConnection connection,
        long initialReadyCount,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        IChannel channel = consumptionChannel.Channel;
        CancellationToken shutdownToken = consumptionChannel.ShutdownToken;

        await channel.BasicQosAsync(0, GetEffectivePrefetch(request), false, cancellationToken).ConfigureAwait(true);

        using var idleCts = new CancellationTokenSource();
        using var maxDurationCts = new CancellationTokenSource();
        var cycle = new ConsumptionCycle(initialReadyCount, request.MaxMessages, request.StopAfterInitialQueueLength, request.IdleTimeout.HasValue ? idleCts : null, request.IdleTimeout ?? Timeout.InfiniteTimeSpan);

        // Caps local parallelism when a custom ChannelFactory dispatches more deliveries than MaxLocalConcurrency.
        // With the default channel (dispatch concurrency == MaxLocalConcurrency) it never blocks.
        var localConcurrency = new SemaphoreSlim(request.MaxLocalConcurrency, request.MaxLocalConcurrency);
        var consumer = new AsyncEventingBasicConsumer(channel);

        // Processes one ADMITTED delivery: handler + settlement. Owns the concurrency permit and the in-flight slot,
        // releases both in its finally, and never throws.
        async Task ProcessAdmittedAsync(BasicDeliverEventArgs eventArgs, byte[] rentedBody, DynamicQueueConsumeStatus? limitStatus)
        {
            bool settlementAttempted = false;

            try
            {
                using IServiceScope scope = this.serviceProvider.CreateScope();

                ILogger<DynamicQueueConsumer> logger = scope.ServiceProvider.GetRequiredService<ILogger<DynamicQueueConsumer>>();

                IAmqpSerializer serializer = scope.ServiceProvider.GetRequiredService<IAmqpSerializer>();

                T message = serializer.Deserialize<T>(eventArgs);

                // Handler and settlement share the shutdown token: it is canceled only when the shutdown budget is
                // exhausted, so stop rules never cancel a message in progress nor its ack.
                IAmqpContext context = new AmqpContext(logger, shutdownToken)
                {
                    Request = eventArgs,
                    Channel = channel,
                    Connection = connection,
                    MessageObject = message,
                    QueueName = request.QueueName,
                    Serializer = serializer,
                    ServiceProvider = scope.ServiceProvider,
                };

                IAmqpResult messageResult = await request.OnMessageAsync(message, context).ConfigureAwait(true);

                // Set before executing: a failure inside the settlement must never be followed by a second settlement.
                settlementAttempted = true;
                await messageResult.ExecuteAsync(context).ConfigureAwait(true);

                cycle.CountSettlement(messageResult);
            }
            catch (Exception) when (shutdownToken.IsCancellationRequested)
            {
                // Shutdown budget exhausted: the processing is abandoned. Whatever failed now (its cancellation, a late
                // ack on the closed channel, a torn-down dependency) is a consequence of the abort: never settle (the
                // channel close returns the delivery; a nack without requeue would dead-letter it) and never report it
                // as the cycle's failure.
            }
            catch (Exception exception)
            {
                cycle.SetFailure(exception);

                if (!settlementAttempted
                    && await TryNackUnhandledDeliveryAsync(channel, eventArgs.DeliveryTag, shutdownToken).ConfigureAwait(true))
                {
                    cycle.CountUnhandledNack();
                }

                cycle.RequestStop(DynamicQueueConsumeStatus.Faulted);
            }
            finally
            {
                // After the handler and the settlement: the body is valid until the end of the processing. An
                // abandoned processing keeps its buffer until it ends.
                if (rentedBody != null)
                {
                    ArrayPool<byte>.Shared.Return(rentedBody);
                }

                _ = localConcurrency.Release();

                // Stop BEFORE leaving the in-flight set: once stopping is set, MarkFinished does not re-arm the
                // idle timer, so the limit status cannot be overtaken by an idle stop.
                if (limitStatus.HasValue)
                {
                    cycle.RequestStop(limitStatus.Value);
                }

                cycle.MarkFinished();
            }
        }

        consumer.ReceivedAsync += async (_, eventArgs) =>
        {
            // Deliveries after the stop are NOT nacked one by one: the channel close returns all of them in a single
            // broker-side operation. They are not counted as received and never touch the in-flight counter, so they
            // cannot hold the drain nor re-arm the idle timer.
            if (cycle.IsStopping)
            {
                return;
            }

            try
            {
                // Bounded by the shutdown budget only: neither a stop rule nor the caller's token cancels this wait.
                await localConcurrency.WaitAsync(shutdownToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            // Authoritative check: admission and the stop flag are linearized by the same lock (see ConsumptionCycle).
            if (!cycle.TryAdmit(out DynamicQueueConsumeStatus? limitStatus))
            {
                _ = localConcurrency.Release();
                return;
            }

            // The processing may outlive this callback (see below), but the delivery body is rented by the client
            // and only valid until the callback returns: process a private copy, in a buffer from
            // ArrayPool<byte>.Shared that the processing returns in its finally.
            int bodyLength = eventArgs.Body.Length;
            byte[] rentedBody = null;
            ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
            if (bodyLength > 0)
            {
                rentedBody = ArrayPool<byte>.Shared.Rent(bodyLength);
                eventArgs.Body.Span.CopyTo(rentedBody);
                body = new ReadOnlyMemory<byte>(rentedBody, 0, bodyLength);
            }

            var delivery = new BasicDeliverEventArgs(
                eventArgs.ConsumerTag,
                eventArgs.DeliveryTag,
                eventArgs.Redelivered,
                eventArgs.Exchange,
                eventArgs.RoutingKey,
                eventArgs.BasicProperties,
                body,
                eventArgs.CancellationToken);

            // Started inline (OnMessageAsync is asynchronous by contract): it can be abandoned from its first pending
            // await on. Caveat (documented on OnMessageAsync): a handler that blocks synchronously BEFORE its first
            // await holds this callback, and with it the channel close, until it returns.
            Task processing = ProcessAdmittedAsync(delivery, rentedBody, limitStatus);
            if (processing.IsCompleted)
            {
                // Fast path: processed and settled synchronously; the processing never faults.
                return;
            }

            try
            {
                // Normally this simply awaits the processing. When the shutdown budget is exhausted the callback
                // ABANDONS the stuck processing and returns: RabbitMQ.Client handles channel.close-ok on the
                // connection's reader loop and awaits the consumer dispatcher workers there, so a dispatcher worker
                // stuck in a handler would freeze the whole connection until the handler returned (the channel close
                // would only finish at ContinuationTimeout). The abandoned processing keeps its in-flight slot; its
                // late ack fails on the closed channel and the broker redelivers the message (at-least-once).
                await processing.WaitAsync(shutdownToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
            {
            }
        };

        consumer.UnregisteredAsync += (_, _) =>
        {
            // Raised for the broker's basic.cancel, for our own cancel-ok AND for any channel shutdown
            // (AsyncDefaultBasicConsumer.HandleChannelShutdownAsync sets ShutdownReason and then calls OnCancelAsync,
            // in the same dispatcher flow, so the read below is ordered after the write). canceledByClient is set
            // before our BasicCancelAsync, so a cancellation observed before that, without a channel shutdown, is
            // broker-initiated (queue deleted, policy, leader change, ...). Channel shutdowns are handled below.
            if (!cycle.CanceledByClient && consumer.ShutdownReason == null)
            {
                cycle.MarkBrokerCanceled();
                cycle.RequestStop(DynamicQueueConsumeStatus.Interrupted);
            }

            return Task.CompletedTask;
        };

        consumer.ShutdownAsync += (_, _) =>
        {
            // ANY channel shutdown stops the cycle, including a clean one (reply code 200): the owner of a shared
            // connection closing it with "Goodbye" leaves the channel dead, and a cycle bounded only by MaxMessages or
            // StopAfterInitialQueueLength would otherwise wait forever. Our own close happens after the stop, where
            // RequestStop is a no-op (the first status wins).
            cycle.RequestStop(DynamicQueueConsumeStatus.Interrupted);
            return Task.CompletedTask;
        };

        string consumerTag = null;
        DynamicQueueConsumeStatus status;
        bool inFlightDrainTimedOut;

        try
        {
            consumerTag = await channel.BasicConsumeAsync(
                queue: request.QueueName,
                autoAck: false,
                consumerTag: string.Empty,
                noLocal: true,
                exclusive: false,
                arguments: null,
                consumer: consumer,
                cancellationToken: cancellationToken).ConfigureAwait(true);

            // From here on, every stop rule is event driven and only REQUESTS a graceful stop.
            using CancellationTokenRegistration callerStop = cancellationToken.Register(static state => ((ConsumptionCycle)state).RequestStop(DynamicQueueConsumeStatus.Interrupted), cycle);
            using CancellationTokenRegistration idleStop = idleCts.Token.Register(static state => ((ConsumptionCycle)state).RequestStop(DynamicQueueConsumeStatus.IdleTimeoutReached), cycle);
            using CancellationTokenRegistration maxDurationStop = maxDurationCts.Token.Register(static state => ((ConsumptionCycle)state).RequestStop(DynamicQueueConsumeStatus.MaxDurationReached), cycle);

            if (request.MaxDuration.HasValue)
            {
                // Measured from the start of ConsumeAsync, so MaxCycleDuration (MaxDuration + ShutdownBudget) bounds the cycle.
                TimeSpan remaining = request.MaxDuration.Value - stopwatch.Elapsed;
                maxDurationCts.CancelAfter(remaining <= TimeSpan.Zero ? TimeSpan.Zero : Min(remaining, s_maxTimerDelay));
            }

            // Covers a queue that drained between the passive declare and the consume. Armed only while idle:
            // a delivery may already be in progress at this point.
            cycle.ArmIdleTimerIfIdle();

            status = await cycle.Completion.ConfigureAwait(true);
        }
        finally
        {
            // Runs on success and on setup failure (deliveries may already be in flight after BasicConsumeAsync).
            cycle.RequestStop(DynamicQueueConsumeStatus.Interrupted);
            consumptionChannel.ArmShutdownBudget();

            cycle.MarkCanceledByClient();
            if (consumerTag != null)
            {
                await TryCancelConsumerAsync(channel, consumerTag, shutdownToken).ConfigureAwait(true);
            }

            // Wait ONLY for the admitted messages; unadmitted deliveries stay unacknowledged for the close.
            Task drained = cycle.GetDrainedTask();
            try
            {
                await drained.WaitAsync(shutdownToken).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
            }

            inFlightDrainTimedOut = !drained.IsCompleted;

            // Close BEFORE counting, even if the drain timed out: the close returns every unacknowledged delivery
            // to the queue at once (ordering preserved), and the late ack of a stuck handler fails -> redelivery.
            // Bounded by the end of the shutdown budget (see ConsumptionChannel).
            _ = await consumptionChannel.CloseAsync().ConfigureAwait(true);
        }

        // Frozen here: a processing abandoned by the exhausted budget may still finish later (during the count, or
        // after the return) and must not change the reported outcome.
        CycleSnapshot snapshot = cycle.Snapshot();

        // Counted on a new short-lived channel: queue.declare-ok only reports ready messages, and the unacknowledged
        // deliveries of this cycle become ready only after the close above. Skipped when the budget was exhausted,
        // and bounded by the end of the budget.
        long? remainingReadyCount = shutdownToken.IsCancellationRequested
            ? null
            : await TryCountReadyMessagesAsync(connection, request.QueueName, consumptionChannel.CloseDeadline).ConfigureAwait(true);

        return new DynamicQueueConsumeResult
        {
            Status = status,
            QueueName = request.QueueName,
            InitialReadyCount = initialReadyCount,
            RemainingReadyCount = remainingReadyCount,
            MessagesReceived = snapshot.Received,
            MessagesAcked = snapshot.Acked,
            MessagesNacked = snapshot.Nacked,
            MessagesRejected = snapshot.Rejected,
            Elapsed = stopwatch.Elapsed,
            BrokerCanceledConsumer = snapshot.BrokerCanceled,
            InFlightDrainTimedOut = inFlightDrainTimedOut,
            Exception = snapshot.Failure,
        };
    }

    private static ushort GetEffectivePrefetch<T>(DynamicQueueConsumeRequest<T> request)
    {
        if (!request.MaxMessages.HasValue)
        {
            return request.PrefetchCount;
        }

        // A prefetch above MaxMessages is unreachable and only grows the set of deliveries the close must return;
        // zero would mean "unlimited" in AMQP.
        return (ushort)Math.Clamp(request.PrefetchCount, 1, Math.Min(request.MaxMessages.Value, ushort.MaxValue));
    }

    private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Consumer cancellation is best-effort: the channel close that follows cancels the consumer anyway.")]
    private static async Task TryCancelConsumerAsync(IChannel channel, string consumerTag, CancellationToken shutdownToken)
    {
        try
        {
            await channel.BasicCancelAsync(consumerTag, false, shutdownToken).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Budget exhausted, channel already closed by the broker, or consumer already canceled.
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Unhandled dynamic deliveries are settled best-effort before returning a faulted result.")]
    private static async ValueTask<bool> TryNackUnhandledDeliveryAsync(IChannel channel, ulong deliveryTag, CancellationToken shutdownToken)
    {
        try
        {
            await channel.BasicNackAsync(
                deliveryTag,
                multiple: false,
                requeue: false,
                cancellationToken: shutdownToken).ConfigureAwait(true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Remaining count is best-effort diagnostic information.")]
    private static async Task<long?> TryCountReadyMessagesAsync(IConnection connection, string queueName, CancellationToken deadline)
    {
        if (deadline.IsCancellationRequested)
        {
            return null;
        }

        IChannel countChannel = null;
        try
        {
            countChannel = await connection.CreateChannelAsync(cancellationToken: deadline).ConfigureAwait(true);
            QueueDeclareOk remaining = await countChannel.QueueDeclarePassiveAsync(queueName, deadline).ConfigureAwait(true);
            return remaining.MessageCount;
        }
        catch (OperationInterruptedException exception) when (exception.ShutdownReason?.ReplyCode == AmqpNotFound)
        {
            return 0;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (countChannel != null)
            {
                _ = await BoundedChannelClose.CloseAndDisposeAsync(countChannel, deadline).ConfigureAwait(true);
            }
        }
    }

    private static DynamicQueueConsumeStatus? GetMessageLimitStopStatus(
        int? maxMessages,
        bool stopAfterInitialQueueLength,
        long initialReadyCount,
        int currentReceived)
    {
        if (maxMessages.HasValue && currentReceived >= maxMessages.Value)
        {
            return DynamicQueueConsumeStatus.MaxMessagesReached;
        }

        if (stopAfterInitialQueueLength && currentReceived >= initialReadyCount)
        {
            return DynamicQueueConsumeStatus.InitialQueueLengthReached;
        }

        return null;
    }

    private static DynamicQueueConsumeResult BuildStartDecisionResult(
        string queueName,
        long initialReadyCount,
        TimeSpan elapsed,
        DynamicQueueStartDecision startDecision)
    {
        DynamicQueueConsumeStatus status = startDecision.Type switch
        {
            DynamicQueueStartDecisionType.Skip => DynamicQueueConsumeStatus.Skipped,
            DynamicQueueStartDecisionType.Defer => DynamicQueueConsumeStatus.Deferred,
            DynamicQueueStartDecisionType.Fail => DynamicQueueConsumeStatus.Faulted,
            _ => DynamicQueueConsumeStatus.Completed,
        };

        return new DynamicQueueConsumeResult
        {
            Status = status,
            QueueName = queueName,
            InitialReadyCount = initialReadyCount,
            Elapsed = elapsed,
            Exception = startDecision.Exception,
        };
    }

    private async ValueTask InvokeAfterStopAsync<T>(
        DynamicQueueConsumeRequest<T> request,
        IReadOnlyDictionary<string, object> metadata,
        DynamicQueueConsumeResult result,
        CancellationToken hookToken)
    {
        if (request.AfterStopAsync != null)
        {
            await request.AfterStopAsync(
                new DynamicQueueStopContext(result, this.serviceProvider, metadata),
                hookToken).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Owns the consumption channel and the shutdown budget. Closing is idempotent so the cycle can close the channel
    /// before counting the remaining messages and the outer flow can still guarantee the close on every other path.
    /// </summary>
    /// <remarks>
    /// The budget is split in two deadlines, both measured from the moment it is armed (the stop):
    /// <see cref="ShutdownToken"/> (handlers, settlement, consumer cancellation, drain) fires after the budget minus the
    /// close reserve (<see cref="BoundedChannelClose.GetCloseReserve(TimeSpan)"/>), and <see cref="CloseDeadline"/>
    /// (channel close and remaining count) fires at the end of the budget. Nothing in the cycle waits past it.
    /// </remarks>
    private sealed class ConsumptionChannel : IDisposable
    {
        private readonly CancellationTokenSource shutdownCts = new();
        private readonly CancellationTokenSource closeDeadlineCts = new();
        private readonly TimeSpan shutdownBudget;
        private readonly TimeSpan drainBudget;
        private int budgetArmed;
        private int closed;

        public ConsumptionChannel(IChannel channel, TimeSpan shutdownBudget)
        {
            this.Channel = channel;
            this.shutdownBudget = BoundedChannelClose.ClampTimerDelay(shutdownBudget);
            this.drainBudget = this.shutdownBudget - BoundedChannelClose.GetCloseReserve(this.shutdownBudget);
            this.ShutdownToken = this.shutdownCts.Token;
            this.CloseDeadline = this.closeDeadlineCts.Token;
        }

        public IChannel Channel { get; }

        /// <summary>
        /// Canceled when the drain part of the shutdown budget is exhausted. Captured once so it stays readable after
        /// disposal.
        /// </summary>
        public CancellationToken ShutdownToken { get; }

        /// <summary>
        /// Canceled at the end of the shutdown budget: bounds the channel close and the remaining count.
        /// </summary>
        public CancellationToken CloseDeadline { get; }

        /// <summary>
        /// Starts the single shutdown budget. Arm-once: a second CancelAfter would silently extend the budget.
        /// </summary>
        public void ArmShutdownBudget()
        {
            if (Interlocked.Exchange(ref this.budgetArmed, 1) == 0)
            {
                this.shutdownCts.CancelAfter(this.drainBudget);
                this.closeDeadlineCts.CancelAfter(this.shutdownBudget);
            }
        }

        public async ValueTask<bool> CloseAsync()
        {
            if (Interlocked.Exchange(ref this.closed, 1) != 0)
            {
                return true;
            }

            this.ArmShutdownBudget();
            return await BoundedChannelClose.CloseAndDisposeAsync(this.Channel, this.CloseDeadline).ConfigureAwait(true) == null;
        }

        // Safe with callbacks still alive after a timed-out drain: in that case the token is already canceled, and
        // Register/IsCancellationRequested on a canceled (or disposed, never-canceled) source do not throw.
        public void Dispose()
        {
            this.shutdownCts.Dispose();
            this.closeDeadlineCts.Dispose();
        }
    }

    private readonly record struct CycleSnapshot(int Received, int Acked, int Nacked, int Rejected, bool BrokerCanceled, Exception Failure);

    /// <summary>
    /// Shared state of one consumption cycle, touched by the dispatcher callbacks, the timer callbacks (idle, max
    /// duration, caller token) and the cycle's own flow.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The admission of a delivery (stop check + message limit + in-flight increment) and the stop flag are written
    /// under the same lock. Linearizing on that lock, an admission either happens before the stop (and then the
    /// drained task observed after the stop is pending until the message finishes) or after it (and the delivery is
    /// rejected). There is no interleaving where a delivery is admitted after the drained task was observed as
    /// completed, so no handler starts after the drain was declared complete.
    /// </para>
    /// <para>
    /// The idle CancellationTokenSource is touched only under the lock and only while not stopping, so the cycle may
    /// dispose it right after the stop even with callbacks still alive.
    /// </para>
    /// </remarks>
    private sealed class ConsumptionCycle
    {
        private readonly object gate = new();
        private readonly TaskCompletionSource<DynamicQueueConsumeStatus> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly long initialReadyCount;
        private readonly int? maxMessages;
        private readonly bool stopAfterInitialQueueLength;
        private readonly CancellationTokenSource idleCts;
        private readonly TimeSpan idleTimeout;

        private bool stopping;
        private int stoppingFlag;
        private int inFlight;
        private int received;
        private TaskCompletionSource drained = CreateCompletedDrain();

        private int acked;
        private int nacked;
        private int rejected;
        private int canceledByClient;
        private int brokerCanceled;
        private Exception failure;

        public ConsumptionCycle(long initialReadyCount, int? maxMessages, bool stopAfterInitialQueueLength, CancellationTokenSource idleCts, TimeSpan idleTimeout)
        {
            this.initialReadyCount = initialReadyCount;
            this.maxMessages = maxMessages;
            this.stopAfterInitialQueueLength = stopAfterInitialQueueLength;
            this.idleCts = idleCts;
            this.idleTimeout = idleTimeout <= s_maxTimerDelay ? idleTimeout : s_maxTimerDelay;
        }

        public Task<DynamicQueueConsumeStatus> Completion => this.completion.Task;

        /// <summary>
        /// Lock-free fast path; <see cref="TryAdmit"/> is the authoritative check.
        /// </summary>
        public bool IsStopping => Volatile.Read(ref this.stoppingFlag) == 1;

        public bool CanceledByClient => Volatile.Read(ref this.canceledByClient) == 1;

        public bool BrokerCanceled => Volatile.Read(ref this.brokerCanceled) == 1;

        public int Received
        {
            get
            {
                lock (this.gate)
                {
                    return this.received;
                }
            }
        }

        public int Acked => Volatile.Read(ref this.acked);

        public int Nacked => Volatile.Read(ref this.nacked);

        public int Rejected => Volatile.Read(ref this.rejected);

        public Exception Failure => Volatile.Read(ref this.failure);

        public void RequestStop(DynamicQueueConsumeStatus status)
        {
            lock (this.gate)
            {
                this.stopping = true;
                Volatile.Write(ref this.stoppingFlag, 1);
            }

            // First status wins. RunContinuationsAsynchronously: never runs the cycle flow inline on a timer,
            // dispatcher or caller-cancellation thread.
            _ = this.completion.TrySetResult(status);
        }

        public bool TryAdmit(out DynamicQueueConsumeStatus? limitStatus)
        {
            lock (this.gate)
            {
                limitStatus = null;

                if (this.stopping)
                {
                    return false;
                }

                // Rejected by the limit: left unacknowledged, not counted, and it does NOT request the stop (the last
                // admitted message requests it after settling, so the budget never runs against that message).
                if (this.maxMessages.HasValue && this.received >= this.maxMessages.Value)
                {
                    return false;
                }

                if (this.stopAfterInitialQueueLength && this.received >= this.initialReadyCount)
                {
                    return false;
                }

                this.received++;
                if (this.inFlight++ == 0)
                {
                    this.drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

                    // No longer idle: the idle clock must not run while a message is being processed.
                    this.idleCts?.CancelAfter(Timeout.InfiniteTimeSpan);
                }

                limitStatus = GetMessageLimitStopStatus(this.maxMessages, this.stopAfterInitialQueueLength, this.initialReadyCount, this.received);
                return true;
            }
        }

        public void MarkFinished()
        {
            lock (this.gate)
            {
                if (--this.inFlight == 0)
                {
                    _ = this.drained.TrySetResult();

                    // Idle again: the clock counts from the END of the last message (handler + settlement).
                    if (!this.stopping)
                    {
                        this.idleCts?.CancelAfter(this.idleTimeout);
                    }
                }
            }
        }

        public void ArmIdleTimerIfIdle()
        {
            lock (this.gate)
            {
                if (!this.stopping && this.inFlight == 0)
                {
                    this.idleCts?.CancelAfter(this.idleTimeout);
                }
            }
        }

        /// <summary>
        /// Must be called after <see cref="RequestStop"/>: from then on no admission can replace the drained task.
        /// </summary>
        public Task GetDrainedTask()
        {
            lock (this.gate)
            {
                return this.drained.Task;
            }
        }

        public CycleSnapshot Snapshot() => new(this.Received, this.Acked, this.Nacked, this.Rejected, this.BrokerCanceled, this.Failure);

        public void MarkCanceledByClient() => Volatile.Write(ref this.canceledByClient, 1);

        public void MarkBrokerCanceled() => Volatile.Write(ref this.brokerCanceled, 1);

        public void SetFailure(Exception exception) => _ = Interlocked.CompareExchange(ref this.failure, exception, null);

        public void CountUnhandledNack() => _ = Interlocked.Increment(ref this.nacked);

        public void CountSettlement(IAmqpResult messageResult)
        {
            if (messageResult is AckResult)
            {
                _ = Interlocked.Increment(ref this.acked);
            }
            else if (messageResult is NackResult)
            {
                _ = Interlocked.Increment(ref this.nacked);
            }
            else if (messageResult is RejectResult)
            {
                _ = Interlocked.Increment(ref this.rejected);
            }
        }

        private static TaskCompletionSource CreateCompletedDrain()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tcs.SetResult();
            return tcs;
        }
    }
}

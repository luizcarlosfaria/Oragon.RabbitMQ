// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using Oragon.RabbitMQ.Consumer.Dispatch;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Oragon.RabbitMQ.Serialization;
using Microsoft.Extensions.Logging;
using Oragon.RabbitMQ.Consumer.Actions;
using Microsoft.Extensions.DependencyInjection;
using Polly;
using RabbitMQ.Client.Exceptions;
using Oragon.RabbitMQ.Consumer.ArgumentBinders;

namespace Oragon.RabbitMQ.Consumer;


/// <summary>
/// Represents a consumer that consumes messages from a queue.
/// </summary>
/// <remarks>
/// <para>
/// Handlers that return a <see cref="Task"/> are started inline on the consumer callback and can be abandoned, when the
/// shutdown budget expires, from their first pending await on; an async handler that blocks synchronously BEFORE its
/// first await cannot be abandoned and holds the channel close (and every channel of the connection) until it
/// returns. Synchronous handlers (void or any non-Task return type) run on the thread pool and can always be abandoned.
/// </para>
/// <para>
/// <c>IAmqpContext.Request.Body</c> (and the message bound from it) is read from a pooled copy of the delivery body,
/// valid until the processing (handler and settlement) ends. A handler must not keep a reference to the body after it
/// completes: copy it (<c>ToArray()</c>) if it must outlive the handler.
/// </para>
/// </remarks>
public class QueueConsumer : IHostedAmqpConsumer
{
    private readonly ILogger logger;
    private readonly ConsumerDescriptor consumerDescriptor;
    private Dispatcher dispatcher;
    private AsyncEventingBasicConsumer asyncBasicConsumer;
    private IConnection connection;
    private IChannel channel;
    private string consumerTag;
    private CancellationTokenSource cancellationTokenSource;
    private IAmqpSerializer serializer;
    private bool ownsConnection;
    private volatile bool wasStarted;
    private volatile bool isConsuming;
    private volatile bool isInitialized;

    // Shutdown model (see StopAsync/DisposeAsync):
    // - Admission (gate check + inFlightMessages++) and the gate closing are linearized by admissionLock: once the gate
    //   is closed and inFlightMessages == 0 was observed under the lock, no handler can start anymore.
    // - The abort budget (DrainTimeout, or DefaultShutdownBudget without graceful options) is armed ONCE, at the first
    //   stop/dispose. When it expires, dispatcher callbacks abandon their handlers. Dispose also fires it right away,
    //   after the wait for the admitted handlers, so no callback holds the channel close.
    // - Two tokens: the HANDLER token (handlerToken: stop with CancelContextTokenOnStop, dispose, budget) and the
    //   SETTLEMENT token (abortToken: budget only). Asking a handler to stop never cancels the ack of a handler that
    //   finishes anyway within the budget. Both are captured once in StartAsync and read lock-free afterwards.
    // - StopAsync waits for the admitted handlers (always, bounded by the budget and by the host token): it runs before
    //   the host disposes the container, so the handlers still see a live connection and live singletons.
    // - deliveriesEnded completes when the dispatcher runs our consumer's cancel-ok/cancel/shutdown work item. The
    //   dispatcher queue is FIFO, so every delivery queued before it has already been handed to a callback.
    private static readonly TimeSpan s_defaultShutdownBudget = TimeSpan.FromSeconds(30);
    private readonly object admissionLock = new();
    private bool stopRequested;
    private bool admissionClosed;
    private int inFlightMessages;
    private int stopStarted;
    private int disposed;
    private TaskCompletionSource idleWaiter;
    private TaskCompletionSource deliveriesEnded;
    private CancellationToken handlerToken;
    private CancellationTokenSource abortCancellationTokenSource;
    private CancellationToken abortToken;

    /// <summary>
    /// Gets a value indicating whether the consumer was started.
    /// </summary>
    public bool WasStarted => this.wasStarted;

    /// <summary>
    /// Gets a value indicating whether the consumer is consuming messages.
    /// </summary>
    public bool IsConsuming => this.isConsuming;

    /// <summary>
    /// Gets a value indicating whether the consumer is initialized.
    /// </summary>
    public bool IsInitialized => this.isInitialized;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueueConsumer"/> class.
    /// </summary>
    /// <param name="logger"></param>
    /// <param name="consumerDescriptor"></param>
    public QueueConsumer(ILogger logger, ConsumerDescriptor consumerDescriptor)
    {
        this.logger = logger;
        this.consumerDescriptor = consumerDescriptor;

    }

    /// <summary>
    /// Initializes the consumer.
    /// </summary>
    /// <exception cref="NotImplementedException"></exception>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (this.IsInitialized) throw new InvalidOperationException("The consumer is already initialized");

        this.dispatcher = new Dispatcher(this.consumerDescriptor);

        this.serializer = this.consumerDescriptor.SerializerFactory(this.consumerDescriptor.ApplicationServiceProvider);

        this.connection = await this.consumerDescriptor.ConnectionFactory(this.consumerDescriptor.ApplicationServiceProvider, cancellationToken).ConfigureAwait(true);
        await this.DetermineConnectionOwnershipAsync(cancellationToken).ConfigureAwait(true);

        this.channel = await this.consumerDescriptor
            .ChannelFactory(this.consumerDescriptor.ApplicationServiceProvider, this.connection, cancellationToken)
            .ConfigureAwait(true);
        await this.ValidateServiceBindingsAsync().ConfigureAwait(true);

        if (this.consumerDescriptor.TopologyInitializer != null)
        {
            await this.consumerDescriptor
                .TopologyInitializer(this.consumerDescriptor.ApplicationServiceProvider, this.channel, cancellationToken)
                .ConfigureAwait(true);
        }
        
        await this.WaitQueueCreationAsync(cancellationToken).ConfigureAwait(true);

        await this.channel.BasicQosAsync(0, this.consumerDescriptor.PrefetchCount, false, cancellationToken).ConfigureAwait(true);

        this.connection.ConnectionShutdownAsync += this.ConnectionShutdownAsync;
        this.connection.ConnectionBlockedAsync += this.ConnectionBlockedAsync;
        this.connection.ConnectionUnblockedAsync += this.ConnectionUnblockedAsync;

        this.asyncBasicConsumer = new AsyncEventingBasicConsumer(this.channel);
        this.asyncBasicConsumer.ReceivedAsync += this.ReceiveAsync;
        this.asyncBasicConsumer.RegisteredAsync += this.RegisteredAsync;
        this.asyncBasicConsumer.UnregisteredAsync += this.UnregisteredAsync;
        this.asyncBasicConsumer.ShutdownAsync += this.ShutdownAsync;

        this.isInitialized = true;
    }


    /// <summary>
    /// Waits for the queue creation asynchronously.
    /// </summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    // Add this static field to define the LoggerMessage delegate
    private static readonly Action<ILogger, string, TimeSpan, Exception> s_logQueueNotFound = LoggerMessage.Define<string, TimeSpan>(
        LogLevel.Warning,
        new EventId(2, nameof(WaitQueueCreationAsync)),
        "Queue {QueueName} not found... We will try in {Tempo}."
    );

    /// <summary>
    /// Waits for the queue creation asynchronously.
    /// </summary>
    /// <returns></returns>
    protected virtual async Task WaitQueueCreationAsync(CancellationToken cancellationToken)
    {
        await Policy
            .Handle<OperationInterruptedException>()
            .WaitAndRetryAsync(5, retryAttempt =>
            {
                var timeToWait = TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                s_logQueueNotFound(this.logger, this.consumerDescriptor.QueueName, timeToWait, null);
                return timeToWait;
            })
            .ExecuteAsync(async (ct) =>
            {
                using IChannel testModel = await this.connection.CreateChannelAsync(cancellationToken: ct).ConfigureAwait(true);

                _ = await testModel.QueueDeclarePassiveAsync(this.consumerDescriptor.QueueName, ct).ConfigureAwait(true);

                await testModel.CloseAsync(cancellationToken: ct).ConfigureAwait(true);
            }, cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Validates the consumer configuration.
    /// </summary>
    public Task ValidateServiceBindingsAsync()
    {
        using IServiceScope scope = this.consumerDescriptor.ApplicationServiceProvider.CreateScope();

        foreach (FromServicesArgumentBinder binder in this.dispatcher.GetArgumentBindersOfType<FromServicesArgumentBinder>())
        {
            try
            {
                _ = binder.GetValue(scope.ServiceProvider);
            }
            catch (Exception exception)
            {
                string exceptionMessage = $"Error on get service {binder.ParameterType} ";
                if (!string.IsNullOrWhiteSpace(binder.ServiceKey))
                {
                    exceptionMessage += $" with key '{binder.ServiceKey}'";
                }

                throw new InvalidOperationException(exceptionMessage, exception);
            }
        }

        return Task.CompletedTask;
    }

    private async Task DetermineConnectionOwnershipAsync(CancellationToken cancellationToken)
    {
        IConnection probeConnection = await this.consumerDescriptor.ConnectionFactory(this.consumerDescriptor.ApplicationServiceProvider, cancellationToken).ConfigureAwait(true);
        if (ReferenceEquals(this.connection, probeConnection))
        {
            this.ownsConnection = false;
            return;
        }

        this.ownsConnection = true;

        if (probeConnection.IsOpen)
        {
            await probeConnection.CloseAsync(cancellationToken: cancellationToken).ConfigureAwait(true);
        }

        probeConnection.Dispose();
    }

    /// <summary>
    /// Starts the consumer asynchronously.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task that represents the asynchronous start operation.</returns>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!this.IsInitialized) throw new InvalidOperationException("The consumer is not initialized");
        if (this.IsConsuming) throw new InvalidOperationException("The consumer is already started");

        // A stopped consumer is not restartable: handlers abandoned by its stop may still hold in-flight slots and
        // tokens of the previous run. Build a new consumer instead.
        if (this.WasStarted) throw new InvalidOperationException("The consumer was already started and stopped; a QueueConsumer cannot be restarted.");

        // Only reachable when a previous StartAsync failed before the consumer was registered (nothing was admitted).
        this.cancellationTokenSource?.Dispose();
        this.abortCancellationTokenSource?.Dispose();

        this.abortCancellationTokenSource = new CancellationTokenSource();
        this.abortToken = this.abortCancellationTokenSource.Token;

        // The handler token is also canceled when the shutdown budget expires: the handler is abandoned at that point,
        // and a cooperative handler gets the signal to stop (its cancellation is then recognized as ours, see
        // ConsumerDescriptor.IsShutdownCancellation, and the delivery is left for the channel close to requeue).
        this.cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.abortToken);
        this.handlerToken = this.cancellationTokenSource.Token;
        this.deliveriesEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        this.consumerTag = await this.channel.BasicConsumeAsync(
            queue: this.consumerDescriptor.QueueName,
            autoAck: false,
            consumer: this.asyncBasicConsumer,
            consumerTag: this.consumerDescriptor.ConsumerTag,
            arguments: null,
            exclusive: this.consumerDescriptor.Exclusive,
            noLocal: true,
            cancellationToken: this.handlerToken)
            .ConfigureAwait(true);

        this.wasStarted = true;

        this.isConsuming = true;
    }

    private async Task ReceiveAsync(object sender, BasicDeliverEventArgs eventArgs)
    {
        CancellationToken abort = this.abortToken;

        // Deliveries reaching the callback after the gate closed are neither processed nor settled: the channel close
        // returns all of them to the queue in a single broker-side operation.
        if (!this.TryAdmit(abort))
        {
            s_logDeliveryNotAdmitted(this.logger, eventArgs.DeliveryTag, this.consumerDescriptor.QueueName, null);
            return;
        }

        // The processing may outlive this callback (see below), but the delivery body is rented by the client and only
        // valid until the callback returns: process a private copy, in a buffer from ArrayPool<byte>.Shared. The
        // processing owns that buffer and returns it in its finally, AFTER the settlement (Forward/Reply/RequeueToTail
        // republish Request.Body), also when the callback abandons it.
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

        // Asynchronous handlers start inline (no thread hop): they can be abandoned from their first pending await on.
        // Synchronous handlers run on the thread pool, otherwise a blocked one would hold this callback before any
        // await could be abandoned. Caveat (documented): an async handler that blocks BEFORE its first await is not
        // covered.
        Task processing = this.dispatcher.IsAsynchronousHandler
            ? this.ProcessAdmittedAsync(delivery, rentedBody)
            : Task.Factory.StartNew(s_processOffDispatcher, new AdmittedDelivery(this, delivery, rentedBody), CancellationToken.None, TaskCreationOptions.DenyChildAttach, TaskScheduler.Default).Unwrap();

        if (processing.IsCompleted)
        {
            // Fast path: processed and settled synchronously; ProcessAdmittedAsync never faults.
            return;
        }

        try
        {
            // Normally this simply awaits the processing. When the abort budget expires the callback ABANDONS the
            // stuck handler and returns: RabbitMQ.Client processes channel.close-ok on the connection reader loop and
            // awaits the dispatcher workers there, so a worker stuck in a handler would freeze the whole (possibly
            // shared) connection until the handler returned. The abandoned processing keeps its in-flight slot (and its
            // body buffer); its late settlement is skipped and the broker redelivers the message (at-least-once).
            await processing.WaitAsync(abort).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested)
        {
            s_logHandlerAbandoned(this.logger, delivery.DeliveryTag, this.consumerDescriptor.QueueName, this.ShutdownBudget, null);
        }
    }

    private static readonly Func<object, Task> s_processOffDispatcher = static state =>
    {
        var admitted = (AdmittedDelivery)state;
        return admitted.Consumer.ProcessAdmittedAsync(admitted.Delivery, admitted.RentedBody);
    };

    /// <summary>State of the thread-pool start of a synchronous handler (one allocation instead of a closure).</summary>
    private sealed class AdmittedDelivery(QueueConsumer consumer, BasicDeliverEventArgs delivery, byte[] rentedBody)
    {
        public QueueConsumer Consumer { get; } = consumer;

        public BasicDeliverEventArgs Delivery { get; } = delivery;

        public byte[] RentedBody { get; } = rentedBody;
    }

    /// <summary>
    /// Processes one ADMITTED delivery: deserialization, handler and settlement. Owns the in-flight slot, releases it in
    /// its finally, and never throws.
    /// </summary>
    [SuppressMessage("Style", "IDE0063:Use simple 'using' statement", Justification = "<Pending>")]
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "<Pending>")]
    private async Task ProcessAdmittedAsync(BasicDeliverEventArgs eventArgs, byte[] rentedBody)
    {
        IAmqpContext context = null;
        IAmqpContextAccessor contextAccessor = null;
        try
        {
            using (IServiceScope scope = this.consumerDescriptor.ApplicationServiceProvider.CreateScope())
            {
                (bool canProceed, Exception exception) = this.TryDeserialize(eventArgs, this.dispatcher.MessageType, out object incomingMessage);

                context = this.BuildAmqpContext(eventArgs, scope, incomingMessage);
                contextAccessor = scope.ServiceProvider.GetService<IAmqpContextAccessor>();
                if (contextAccessor is { } accessor)
                {
                    accessor.Current = context;
                }

                IAmqpResult result =
                    canProceed
                    ? await this.dispatcher.DispatchAsync(context).ConfigureAwait(true)
                    : this.consumerDescriptor.ResultForSerializationFailure(context, exception);

                if (ReferenceEquals(result, ConsumerDescriptor.UnsettledByShutdown))
                {
                    s_logProcessingAbortedByShutdown(this.logger, eventArgs.DeliveryTag, this.consumerDescriptor.QueueName, null);
                }
                else
                {
                    await this.ExecuteResultAsync(context, result).ConfigureAwait(true);
                }
            }
        }
        catch (Exception ex)
        {
            if (this.abortToken.IsCancellationRequested)
            {
                // Abandoned by the exhausted budget (or the dispose): never settle, the channel close requeues it.
                s_logProcessingAbortedByShutdown(this.logger, eventArgs.DeliveryTag, this.consumerDescriptor.QueueName, ex);
            }
            else
            {
                s_logErrorOnExecuteResult(this.logger, eventArgs.DeliveryTag, ex);

                await this.TryNackMessageAsync(context, eventArgs.DeliveryTag).ConfigureAwait(true);
            }
        }
        finally
        {
            try
            {
                if (contextAccessor is { } accessor)
                {
                    accessor.Current = null;
                }
            }
            finally
            {
                try
                {
                    // After the settlement and after the handler: the body is valid until the end of the processing.
                    if (rentedBody != null)
                    {
                        ArrayPool<byte>.Shared.Return(rentedBody);
                    }
                }
                finally
                {
                    // Always released: a leaked slot would hold every drain until the abort budget.
                    this.MarkFinished();
                }
            }
        }
    }

    private TimeSpan ShutdownBudget => BoundedChannelClose.ClampTimerDelay(this.consumerDescriptor.GracefulShutdownOptions?.DrainTimeout ?? s_defaultShutdownBudget);

    /// <summary>
    /// Authoritative admission: the gate check and the in-flight increment happen under the same lock that closes the
    /// gate, so no handler is admitted after a drain observed the consumer idle with the gate closed.
    /// </summary>
    private bool TryAdmit(CancellationToken abort)
    {
        lock (this.admissionLock)
        {
            if (this.admissionClosed || abort.IsCancellationRequested)
            {
                return false;
            }

            this.inFlightMessages++;
            return true;
        }
    }

    private void MarkFinished()
    {
        TaskCompletionSource idle = null;
        lock (this.admissionLock)
        {
            this.inFlightMessages--;
            if (this.inFlightMessages == 0)
            {
                idle = this.idleWaiter;
                this.idleWaiter = null;
            }
        }

        _ = idle?.TrySetResult();
    }

    private int ReadInFlightMessages()
    {
        lock (this.admissionLock)
        {
            return this.inFlightMessages;
        }
    }

    /// <summary>
    /// Arms the abort budget exactly once (a second CancelAfter would extend it) and optionally closes the gate.
    /// </summary>
    private void RequestStop(bool closeAdmission)
    {
        bool arm;
        lock (this.admissionLock)
        {
            arm = !this.stopRequested;
            this.stopRequested = true;
            if (closeAdmission)
            {
                this.admissionClosed = true;
            }
        }

        if (arm)
        {
            this.abortCancellationTokenSource?.CancelAfter(this.ShutdownBudget);
        }
    }

    private void CloseAdmission()
    {
        lock (this.admissionLock)
        {
            this.admissionClosed = true;
        }
    }

    /// <summary>
    /// Waits, without polling, until no admitted handler is running. With <paramref name="closeAdmissionWhenIdle"/>
    /// the gate closes in the same critical section that observes the consumer idle.
    /// </summary>
    private async Task<bool> WaitIdleAsync(bool closeAdmissionWhenIdle, CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                Task idle;
                lock (this.admissionLock)
                {
                    if (this.inFlightMessages == 0)
                    {
                        if (closeAdmissionWhenIdle)
                        {
                            this.admissionClosed = true;
                        }

                        return true;
                    }

                    this.idleWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    idle = this.idleWaiter.Task;
                }

                await idle.WaitAsync(cancellationToken).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Result execution failures are delegated to the configured AMQP failure policy.")]
    private async Task ExecuteResultAsync(IAmqpContext context, IAmqpResult result)
    {
        IAmqpContext resultContext = this.CreateResultExecutionContext(context);

        if (this.abortToken.IsCancellationRequested)
        {
            // The processing was abandoned (budget exhausted, or the consumer disposed): its dispatcher callback already
            // returned and the channel close returns the delivery. Settling now (or publishing a Forward/Reply) would
            // race that close.
            s_logProcessingAbortedByShutdown(this.logger, context.Request.DeliveryTag, this.consumerDescriptor.QueueName, null);
            return;
        }

        try
        {
            await result.ExecuteAsync(resultContext).ConfigureAwait(true);
        }
        catch (Exception exception) when (ConsumerDescriptor.IsShutdownCancellation(resultContext, exception) || this.abortToken.IsCancellationRequested)
        {
            // The settlement was canceled by the exhausted budget, or failed after it (typically AlreadyClosed on the
            // closed channel): running the failure policy (by default a nack without requeue) could dead-letter the
            // message. Leave it unsettled; the channel close requeues it. Logged once, as a shutdown event.
            s_logProcessingAbortedByShutdown(this.logger, context.Request.DeliveryTag, this.consumerDescriptor.QueueName, exception);
        }
        catch (Exception exception)
        {
            s_logErrorOnExecuteResult(this.logger, context.Request.DeliveryTag, exception);

            IAmqpResult failureResult = this.consumerDescriptor.ResultForResultExecutionFailure(context, exception);
            try
            {
                await failureResult.ExecuteAsync(resultContext).ConfigureAwait(true);
            }
            catch (Exception failureException)
            {
                s_logErrorOnExecuteResult(this.logger, context.Request.DeliveryTag, failureException);
            }
        }
    }

    /// <summary>
    /// The settlement runs with the SETTLEMENT token (canceled only by the exhausted budget), never with the handler
    /// token: stop (CancelContextTokenOnStop) and dispose cancel the handler token to ask the handler to stop, but a
    /// handler that finishes anyway within the budget must still ack normally instead of being redelivered.
    /// </summary>
    private AmqpContext CreateResultExecutionContext(IAmqpContext context)
    {
        return new AmqpContext(this.logger, this.abortToken)
        {
            Request = context.Request,
            ServiceProvider = context.ServiceProvider,
            Serializer = context.Serializer,
            Connection = context.Connection,
            Channel = context.Channel,
            QueueName = context.QueueName,
            MessageObject = context.MessageObject,
        };
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "<Pending>")]
    private async Task TryNackMessageAsync(IAmqpContext context, ulong deliveryTag)
    {
        if (context?.Channel == null || context.Channel.IsClosed)
        {
            s_logChannelClosedCannotNack(this.logger, deliveryTag, null);
            return;
        }

        try
        {
            // requeue: false → message goes to dead-letter queue (if configured)
            await context.Channel.BasicNackAsync(deliveryTag, multiple: false, requeue: false).ConfigureAwait(true);
        }
        catch (Exception nackEx)
        {
            s_logFailedToNack(this.logger, deliveryTag, nackEx);
        }
    }

    private AmqpContext BuildAmqpContext(BasicDeliverEventArgs eventArgs, IServiceScope scope, object incomingMessage)
    {
        return new AmqpContext(this.logger, this.handlerToken)
        {
            Request = eventArgs,
            ServiceProvider = scope.ServiceProvider,
            Serializer = this.serializer,
            Connection = this.connection,
            Channel = this.channel,
            QueueName = this.consumerDescriptor.QueueName,
            MessageObject = incomingMessage,
        };
    }

    private Task RegisteredAsync(object sender, ConsumerEventArgs eventArgs)
    {
        s_logConsumerRegistered(this.logger, this.consumerDescriptor.QueueName, null);
        return Task.CompletedTask;
    }

    private Task UnregisteredAsync(object sender, ConsumerEventArgs eventArgs)
    {
        this.isConsuming = false;

        // Raised by the dispatcher for our cancel-ok, for the broker's basic.cancel AND for a channel shutdown
        // (ShutdownReason != null). In every case the work item was queued after every delivery of this consumer, so
        // no delivery remains in the dispatcher queue: the drain only has to wait for the admitted handlers. (With
        // dispatch concurrency > 1 a delivery dequeued just before may still reach TryAdmit; the drain closes the gate
        // atomically with the idle check, so such a straggler is rejected and returned by the channel close.)
        _ = this.deliveriesEnded?.TrySetResult();
        s_logConsumerUnregistered(this.logger, this.consumerDescriptor.QueueName, null);
        return Task.CompletedTask;
    }

    private Task ShutdownAsync(object sender, ShutdownEventArgs eventArgs)
    {
        this.isConsuming = false;
        s_logConsumerShutdown(this.logger,
            this.consumerDescriptor.QueueName,
            eventArgs?.ReplyCode ?? 0,
            eventArgs?.ReplyText ?? "Unknown",
            eventArgs?.Initiator.ToString() ?? "Unknown",
            $"ClassId={eventArgs?.ClassId ?? 0}/MethodId={eventArgs?.MethodId ?? 0}",
            eventArgs?.Cause as Exception);
        return Task.CompletedTask;
    }

    private Task ConnectionShutdownAsync(object sender, ShutdownEventArgs eventArgs)
    {
        this.isConsuming = false;
        s_logConnectionShutdown(this.logger,
            this.consumerDescriptor.QueueName,
            this.connection?.ClientProvidedName ?? "Unknown",
            eventArgs?.ReplyCode ?? 0,
            eventArgs?.ReplyText ?? "Unknown",
            eventArgs?.Initiator.ToString() ?? "Unknown",
            $"ClassId={eventArgs?.ClassId ?? 0}/MethodId={eventArgs?.MethodId ?? 0}",
            eventArgs?.Cause as Exception);
        return Task.CompletedTask;
    }

    private Task ConnectionBlockedAsync(object sender, ConnectionBlockedEventArgs eventArgs)
    {
        s_logConnectionBlocked(this.logger,
            this.consumerDescriptor.QueueName,
            this.connection?.ClientProvidedName ?? "Unknown",
            eventArgs?.Reason ?? "Unknown",
            null);
        return Task.CompletedTask;
    }

    private Task ConnectionUnblockedAsync(object sender, AsyncEventArgs eventArgs)
    {
        s_logConnectionUnblocked(this.logger,
            this.consumerDescriptor.QueueName,
            this.connection?.ClientProvidedName ?? "Unknown",
            null);
        return Task.CompletedTask;
    }


    private static readonly Action<ILogger, Exception, Exception> s_logErrorOnDeserialize = LoggerMessage.Define<Exception>(LogLevel.Error, new EventId(1, "MessageObject rejected during deserialization"), "MessageObject rejected during deserialization {ExceptionDetails}");

    private static readonly Action<ILogger, ulong, Exception> s_logErrorOnExecuteResult = LoggerMessage.Define<ulong>(LogLevel.Error, new EventId(3, "ErrorOnExecuteResult"), "Error executing result for message {DeliveryTag}");

    private static readonly Action<ILogger, ulong, Exception> s_logFailedToNack = LoggerMessage.Define<ulong>(LogLevel.Critical, new EventId(4, "FailedToNack"), "Failed to Nack message {DeliveryTag}. Message may be stuck in unacked state.");

    private static readonly Action<ILogger, ulong, Exception> s_logChannelClosedCannotNack = LoggerMessage.Define<ulong>(LogLevel.Critical, new EventId(5, "ChannelClosedCannotNack"), "Channel is closed, cannot Nack message {DeliveryTag}. Message may be stuck in unacked state.");

    private static readonly Action<ILogger, string, Exception> s_logConsumerRegistered = LoggerMessage.Define<string>(LogLevel.Information, new EventId(6, "ConsumerRegistered"), "Consumer registered on queue {QueueName}");

    private static readonly Action<ILogger, string, Exception> s_logConsumerUnregistered = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(7, "ConsumerUnregistered"), "Consumer unregistered from queue {QueueName}");

    private static readonly Action<ILogger, string, ushort, string, string, string, Exception> s_logConsumerShutdown = LoggerMessage.Define<string, ushort, string, string, string>(LogLevel.Error, new EventId(8, "ConsumerShutdown"), "Consumer shutdown on queue {QueueName}. ReplyCode: {ReplyCode}, Reason: {Reason}, Initiator: {Initiator}, AMQP: {AmqpClassMethod}");

    private static readonly Action<ILogger, string, string, ushort, string, string, string, Exception> s_logConnectionShutdown = LoggerMessage.Define<string, string, ushort, string, string, string>(LogLevel.Critical, new EventId(9, "ConnectionShutdown"), "CONNECTION LOST for consumer on queue {QueueName}. ConnectionName: {ConnectionName}, ReplyCode: {ReplyCode}, Reason: {Reason}, Initiator: {Initiator}, AMQP: {AmqpClassMethod}. Consumer will NOT recover automatically — external restart required.");

    private static readonly Action<ILogger, string, string, string, Exception> s_logConnectionBlocked = LoggerMessage.Define<string, string, string>(LogLevel.Warning, new EventId(10, "ConnectionBlocked"), "Connection BLOCKED for consumer on queue {QueueName}. ConnectionName: {ConnectionName}, Reason: {Reason}. RabbitMQ server is under resource pressure (memory/disk). Message delivery may be delayed.");

    private static readonly Action<ILogger, string, string, Exception> s_logConnectionUnblocked = LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(11, "ConnectionUnblocked"), "Connection UNBLOCKED for consumer on queue {QueueName}. ConnectionName: {ConnectionName}. RabbitMQ server resource pressure resolved. Normal operation resumed.");

    private static readonly Action<ILogger, string, Exception> s_logDeserializedNullMessage = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(12, "DeserializedNullMessage"), "Deserialized message is null on queue {QueueName}. The message body may be empty or whitespace.");

    private static readonly Action<ILogger, string, Exception> s_logGracefulShutdownDrainCompleted = LoggerMessage.Define<string>(LogLevel.Information, new EventId(13, "GracefulShutdownDrainCompleted"), "Graceful shutdown drain completed for queue {QueueName}.");

    private static readonly Action<ILogger, string, int, TimeSpan, Exception> s_logGracefulShutdownDrainTimedOut = LoggerMessage.Define<string, int, TimeSpan>(LogLevel.Warning, new EventId(14, "GracefulShutdownDrainTimedOut"), "Graceful shutdown drain timed out for queue {QueueName}. In-flight messages: {InFlightMessages}. Drain timeout: {DrainTimeout}.");

    private static readonly Action<ILogger, string, TimeSpan, Exception> s_logGracefulShutdownBasicCancelTimedOut = LoggerMessage.Define<string, TimeSpan>(LogLevel.Warning, new EventId(15, "GracefulShutdownBasicCancelTimedOut"), "Graceful shutdown BasicCancel timed out for queue {QueueName}. Drain timeout: {DrainTimeout}.");

    private static readonly Action<ILogger, ulong, string, Exception> s_logDeliveryNotAdmitted = LoggerMessage.Define<ulong, string>(LogLevel.Debug, new EventId(16, "DeliveryNotAdmittedAfterStop"), "Delivery {DeliveryTag} on queue {QueueName} reached the consumer after it stopped admitting messages. It is not processed and returns to the queue when the channel closes.");

    private static readonly Action<ILogger, ulong, string, TimeSpan, Exception> s_logHandlerAbandoned = LoggerMessage.Define<ulong, string, TimeSpan>(LogLevel.Warning, new EventId(17, "HandlerAbandonedAfterShutdownBudget"), "Handler for delivery {DeliveryTag} on queue {QueueName} was abandoned after the shutdown budget ({ShutdownBudget}) expired. Its settlement will fail on the closed channel and the broker redelivers the message.");

    private static readonly Action<ILogger, string, int, TimeSpan, Exception> s_logHandlersAbandonedOnDispose = LoggerMessage.Define<string, int, TimeSpan>(LogLevel.Warning, new EventId(18, "HandlersAbandonedOnDispose"), "Closing the channel of queue {QueueName} with {InFlightMessages} handler(s) still running (shutdown budget {ShutdownBudget}, or the host shutdown timeout, expired). They are abandoned and their messages return to the queue.");

    private static readonly Action<ILogger, ulong, string, Exception> s_logProcessingAbortedByShutdown = LoggerMessage.Define<ulong, string>(LogLevel.Information, new EventId(20, "ProcessingCanceledByShutdown"), "Processing of delivery {DeliveryTag} on queue {QueueName} was canceled by the consumer shutdown. It is left unsettled and returns to the queue when the channel closes.");

    private static readonly Action<ILogger, string, Exception> s_logConsumerCancelOnClosedChannel = LoggerMessage.Define<string>(LogLevel.Information, new EventId(21, "ConsumerCancelOnClosedChannel"), "The consumer of queue {QueueName} could not be canceled because its channel or connection is already closed; the broker already canceled it.");

    private static readonly Action<ILogger, string, TimeSpan, Exception> s_logChannelCloseAbandoned = LoggerMessage.Define<string, TimeSpan>(LogLevel.Warning, new EventId(22, "ChannelCloseAbandoned"), "Closing the channel of queue {QueueName} did not complete within {CloseReserve}; the close continues in the background. Unsettled deliveries return to the queue when the broker processes it.");

    private static readonly Action<ILogger, string, Exception> s_logChannelCloseFailed = LoggerMessage.Define<string>(LogLevel.Warning, new EventId(19, "ChannelCloseFailed"), "Closing the channel of queue {QueueName} did not complete cleanly. Unsettled deliveries return to the queue.");



    /// <summary>
    /// Tries to deserialize the received item.
    /// </summary>
    /// <param name="eventArgs">The received item</param>
    /// <param name="type"></param>
    /// <param name="incomingMessage">The deserialized incomingMessage.</param>
    /// <returns><c>true</c> if deserialization is successful; otherwise, <c>false</c>.</returns>
    [SuppressMessage("Design", "CA1031", Justification = "Tratamento de exceção global, isolando uma micro-operação")]
    private (bool, Exception) TryDeserialize(BasicDeliverEventArgs eventArgs, Type type, out object incomingMessage)
    {
        ArgumentNullException.ThrowIfNull(eventArgs, nameof(eventArgs));
        ArgumentNullException.ThrowIfNull(type, nameof(type));

        incomingMessage = default;
        try
        {
            incomingMessage = this.serializer.Deserialize(eventArgs: eventArgs, type: type);
        }
        catch (Exception exception)
        {
            s_logErrorOnDeserialize(this.logger, exception, exception);

            return (false, exception);
        }

        if (incomingMessage is null)
        {
            s_logDeserializedNullMessage(this.logger, this.consumerDescriptor.QueueName, null);
        }

        return (true, null);
    }


    /// <summary>
    /// Stops the consumer asynchronously.
    /// </summary>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <returns>A task that represents the asynchronous stop operation.</returns>
    /// <remarks>
    /// <para>
    /// Arms the shutdown budget (<see cref="GracefulShutdownOptions.DrainTimeout"/>, or 30 seconds without graceful
    /// options), cancels the consumer on the broker and ALWAYS waits for the handlers already admitted, bounded by the
    /// budget and by <paramref name="cancellationToken"/> (the host shutdown timeout). The wait happens here, before
    /// the host disposes the container, so the handlers still run against a live connection and live singletons.
    /// </para>
    /// <para>
    /// With <see cref="GracefulShutdownOptions.WaitForInFlightMessages"/> (and without
    /// <see cref="GracefulShutdownOptions.CancelContextTokenOnStop"/>) every delivery dispatched before the
    /// cancellation, including those still buffered in the client, is processed before the stop completes. Otherwise
    /// no delivery is admitted from here on and only the handlers already running are awaited; buffered deliveries
    /// return to the queue when the channel closes. With <see cref="GracefulShutdownOptions.CancelContextTokenOnStop"/>
    /// the handlers' token is canceled; their settlement is not (a handler that finishes anyway still acks).
    /// </para>
    /// <para>
    /// The basic.cancel is sent bounded by the budget only: an already canceled <paramref name="cancellationToken"/>
    /// limits how long the stop WAITS, never whether the cancellation is sent. A consumer is stopped once; it cannot
    /// be restarted.
    /// </para>
    /// </remarks>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (!this.WasStarted || Interlocked.Exchange(ref this.stopStarted, 1) != 0)
        {
            this.isConsuming = false;
            return;
        }

        GracefulShutdownOptions gracefulOptions = this.consumerDescriptor.GracefulShutdownOptions;
        bool cancelHandlers = gracefulOptions?.CancelContextTokenOnStop == true;

        // Exact drain only when the handlers keep their token: processing buffered deliveries with an already canceled
        // token would be wasted work (they would be left unsettled anyway).
        bool exactDrain = gracefulOptions?.WaitForInFlightMessages == true && !cancelHandlers;

        // Without the exact drain the gate closes right away; with it, the gate stays open until the drain observes
        // the consumer idle after the cancel-ok (or the budget/host token gives up), then closes in the finally.
        this.RequestStop(closeAdmission: !exactDrain);

        using CancellationTokenSource waitCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, this.abortToken);
        CancellationToken waitToken = waitCts.Token;
        try
        {
            await this.CancelConsumerOnBrokerAsync(noWait: false, waitToken).ConfigureAwait(true);

            if (cancelHandlers)
            {
                await this.cancellationTokenSource.CancelAsync().ConfigureAwait(true);
            }

            bool idle = exactDrain
                ? await this.WaitDrainedAsync(waitToken).ConfigureAwait(true)
                : await this.WaitIdleAsync(closeAdmissionWhenIdle: false, waitToken).ConfigureAwait(true);

            if (!idle)
            {
                s_logGracefulShutdownDrainTimedOut(
                    this.logger,
                    this.consumerDescriptor.QueueName,
                    this.ReadInFlightMessages(),
                    this.ShutdownBudget,
                    null);
            }
            else if (exactDrain)
            {
                s_logGracefulShutdownDrainCompleted(this.logger, this.consumerDescriptor.QueueName, null);
            }
        }
        finally
        {
            this.CloseAdmission();
            this.DetachConnectionHandlers();
            this.isConsuming = false;
        }
    }

    /// <summary>
    /// Sends basic.cancel bounded by the shutdown budget only, and waits for it bounded by <paramref name="waitToken"/>.
    /// A channel or connection that is already gone is not an error: the broker canceled the consumer with it.
    /// </summary>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "The abandoned cancellation is only observed.")]
    private async Task CancelConsumerOnBrokerAsync(bool noWait, CancellationToken waitToken)
    {
        IChannel consumerChannel = this.channel;
        if (consumerChannel == null || string.IsNullOrWhiteSpace(this.consumerTag))
        {
            return;
        }

        Task cancel;
        try
        {
            cancel = consumerChannel.BasicCancelAsync(this.consumerTag, noWait, this.abortToken);
        }
        catch (Exception exception)
        {
            cancel = Task.FromException(exception);
        }

        try
        {
            await cancel.WaitAsync(waitToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (waitToken.IsCancellationRequested)
        {
            s_logGracefulShutdownBasicCancelTimedOut(this.logger, this.consumerDescriptor.QueueName, this.ShutdownBudget, null);

            // Keeps running (bounded by the budget and the client's ContinuationTimeout); only observed.
            _ = cancel.ContinueWith(static task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        catch (Exception exception) when (exception is OperationInterruptedException or ObjectDisposedException)
        {
            // OperationInterruptedException includes AlreadyClosedException (connection or channel lost).
            s_logConsumerCancelOnClosedChannel(this.logger, this.consumerDescriptor.QueueName, exception);
        }
    }

    /// <summary>
    /// Exact drain: first the dispatcher must have run our cancel-ok (so no delivery is left in its queue), then every
    /// admitted handler must finish. BasicCancelAsync returns when the cancel-ok is ENQUEUED, not processed, so an
    /// in-flight counter alone can read zero between two queued deliveries.
    /// </summary>
    private async Task<bool> WaitDrainedAsync(CancellationToken shutdownToken)
    {
        try
        {
            await this.deliveriesEnded.Task.WaitAsync(shutdownToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (shutdownToken.IsCancellationRequested)
        {
            return false;
        }

        return await this.WaitIdleAsync(closeAdmissionWhenIdle: true, shutdownToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Closes the channel bounded by the close reserve of the budget (see
    /// <see cref="BoundedChannelClose.GetCloseReserve(TimeSpan)"/>): if the broker does not answer in time, the close is
    /// abandoned in the background and the dispose returns.
    /// </summary>
    private async Task CloseAndDisposeChannelAsync()
    {
        IChannel channelToClose = this.channel;
        if (channelToClose == null)
        {
            return;
        }

        TimeSpan closeReserve = BoundedChannelClose.GetCloseReserve(this.ShutdownBudget);
        using var closeDeadline = new CancellationTokenSource(closeReserve);
        Exception failure = await BoundedChannelClose.CloseAndDisposeAsync(channelToClose, closeDeadline.Token).ConfigureAwait(true);
        if (failure is TimeoutException)
        {
            s_logChannelCloseAbandoned(this.logger, this.consumerDescriptor.QueueName, closeReserve, null);
        }
        else if (failure != null)
        {
            s_logChannelCloseFailed(this.logger, this.consumerDescriptor.QueueName, failure);
        }
    }


    /// <summary>
    /// Disposes the consumer asynchronously.
    /// </summary>
    /// <returns>A value task that represents the asynchronous dispose operation.</returns>
    /// <remarks>
    /// <para>
    /// After <see cref="StopAsync(CancellationToken)"/> (the hosted path) the dispose only closes the channel: the
    /// handlers were awaited by the stop. Handlers still running at this point (the stop gave up at the host shutdown
    /// timeout or at the budget) get their token canceled and are abandoned; their deliveries return to the queue.
    /// </para>
    /// <para>
    /// Disposed without a stop, no delivery is admitted from here on, the handlers' token is canceled (a cooperative
    /// handler stops and its delivery returns to the queue) and the admitted handlers get the shutdown budget to
    /// finish; their settlement is bounded by the budget only, so one that finishes in time acks normally.
    /// </para>
    /// <para>
    /// The channel close is bounded by a reserve of 20% of the budget (at least 1 second, at most half of it); past
    /// that, the close is abandoned in the background.
    /// </para>
    /// </remarks>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref this.disposed, 1) != 0)
        {
            return;
        }

        if (this.WasStarted)
        {
            if (Interlocked.Exchange(ref this.stopStarted, 1) == 0)
            {
                this.RequestStop(closeAdmission: true);
                await this.cancellationTokenSource.CancelAsync().ConfigureAwait(true);

                try
                {
                    if (this.IsConsuming)
                    {
                        await this.CancelConsumerOnBrokerAsync(noWait: true, this.abortToken).ConfigureAwait(true);
                    }
                }
                finally
                {
                    this.DetachConnectionHandlers();
                    this.isConsuming = false;
                }

                if (!await this.WaitIdleAsync(closeAdmissionWhenIdle: false, this.abortToken).ConfigureAwait(true))
                {
                    s_logHandlersAbandonedOnDispose(this.logger, this.consumerDescriptor.QueueName, this.ReadInFlightMessages(), this.ShutdownBudget, null);
                }
            }
            else
            {
                // Stopped: the stop already waited. Ask whatever it left running to stop.
                await this.cancellationTokenSource.CancelAsync().ConfigureAwait(true);

                int stillRunning = this.ReadInFlightMessages();
                if (stillRunning > 0)
                {
                    s_logHandlersAbandonedOnDispose(this.logger, this.consumerDescriptor.QueueName, stillRunning, this.ShutdownBudget, null);
                }
            }

            // Abandons whatever is still running: the dispatcher callbacks return, so no handler holds the channel close
            // (whose close-ok the client processes on the connection reader loop, awaiting those callbacks).
            await this.abortCancellationTokenSource.CancelAsync().ConfigureAwait(true);
        }

        this.DetachConnectionHandlers();

        await this.CloseAndDisposeChannelAsync().ConfigureAwait(true);
        this.channel = null;

        if (this.WasStarted)
        {
            // Disposed only after the channel close: no callback can observe them anymore. Abandoned handlers only
            // read the tokens captured in StartAsync (already canceled), which is safe on a disposed source.
            this.cancellationTokenSource?.Dispose();
            this.abortCancellationTokenSource?.Dispose();
        }

        if (this.connection != null && this.ownsConnection)
        {
            try
            {
                if (this.connection.IsOpen)
                {
                    await this.connection.CloseAsync(cancellationToken: CancellationToken.None).ConfigureAwait(true);
                }
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                this.connection.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        this.connection = null;

        GC.SuppressFinalize(this);
    }

    private void DetachConnectionHandlers()
    {
        if (this.connection == null)
        {
            return;
        }

        try
        {
            this.connection.ConnectionShutdownAsync -= this.ConnectionShutdownAsync;
            this.connection.ConnectionBlockedAsync -= this.ConnectionBlockedAsync;
            this.connection.ConnectionUnblockedAsync -= this.ConnectionUnblockedAsync;
        }
        catch (ObjectDisposedException)
        {
        }
    }


}

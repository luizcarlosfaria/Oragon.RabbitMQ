using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Oragon.RabbitMQ.Consumer;
using Oragon.RabbitMQ.Consumer.Actions;
using Oragon.RabbitMQ.TestsExtensions;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Oragon.RabbitMQ.UnitTests.Oragon_RabbitMQ;

/// <summary>
/// Shutdown model of <see cref="QueueConsumer"/>: admission gate, exact drain, abort budget and async channel close.
/// Deliveries are injected through the captured <see cref="AsyncEventingBasicConsumer"/>, exactly like the client's
/// dispatcher does; the cancel-ok is injected the same way to play the dispatcher's FIFO ordering.
/// </summary>
public class QueueConsumerShutdownModelTests
{
    private const string ConsumerTag = "consumerTag";
    private const string QueueName = "shutdown-queue";

    public class TestMessage
    {
        public string Value { get; set; }
    }

    /// <summary>Captures every log entry (level, event id, message) written by the consumers.</summary>
    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(this.Entries);

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<(LogLevel Level, EventId EventId, string Message)> entries) : ILogger
        {
            public IDisposable BeginScope<TState>(TState state) => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => entries.Enqueue((logLevel, eventId, formatter(state, exception)));
        }
    }

    private sealed class Harness
    {
        public Mock<IChannel> ChannelMock { get; } = new();

        public Mock<IConnection> ConnectionMock { get; } = new();

        public CapturingLoggerProvider Logs { get; } = new();

        /// <summary>Like the real channel: open until a close is attempted.</summary>
        public bool ChannelClosed { get; set; }

        public AsyncEventingBasicConsumer Consumer { get; private set; }

        public ConsumerServer Server { get; private set; }

        public QueueConsumer QueueConsumer => (QueueConsumer)this.Server.Consumers.Single();

        /// <summary>When true, BasicCancelAsync delivers the cancel-ok to the consumer before returning.</summary>
        public bool CancelOkOnBasicCancel { get; set; } = true;

        public static async Task<Harness> StartAsync(Delegate handler, Action<GracefulShutdownOptions> graceful, Action<Harness> configure = null)
        {
            var harness = new Harness();
            configure?.Invoke(harness);

            _ = harness.ChannelMock.Setup(it => it.BasicConsumeAsync(
                    QueueName, false, It.IsAny<string>(), true, false,
                    It.IsAny<IDictionary<string, object>>(),
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()))
                .Callback((string queue, bool autoAck, string tag, bool noLocal, bool exclusive, IDictionary<string, object> arguments, IAsyncBasicConsumer consumer, CancellationToken cancellationToken) => harness.Consumer = (AsyncEventingBasicConsumer)consumer)
                .ReturnsAsync(ConsumerTag);
            _ = harness.ChannelMock.Setup(it => it.BasicCancelAsync(ConsumerTag, false, It.IsAny<CancellationToken>()))
                .Returns(() => harness.CancelOkOnBasicCancel ? harness.Consumer.HandleBasicCancelOkAsync(ConsumerTag) : Task.CompletedTask);
            _ = harness.ChannelMock.Setup(it => it.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Returns(ValueTask.CompletedTask);
            _ = harness.ChannelMock.Setup(it => it.IsOpen).Returns(() => !harness.ChannelClosed);
            _ = harness.ChannelMock.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback(() => harness.ChannelClosed = true)
                .Returns(Task.CompletedTask);

            // First channel: the consumer's; the next ones: the queue-existence probe (closed on its own).
            _ = harness.ConnectionMock.SetupSequence(it => it.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(harness.ChannelMock.Object)
                .ReturnsAsync(new Mock<IChannel>().Object);

            ServiceCollection services = new();
            services.AddRabbitMQConsumer();
            _ = services.AddSingleton(harness.ConnectionMock.Object);
            _ = services.AddLogging(builder => builder.AddProvider(harness.Logs).SetMinimumLevel(LogLevel.Trace));
            _ = services.AddNewtonsoftAmqpSerializer();

            ServiceProvider sp = services.BuildServiceProvider();
            IConsumerDescriptor descriptor = sp.MapQueue(QueueName, handler);
            if (graceful != null)
            {
                _ = descriptor.WithGracefulShutdown(graceful);
            }

            harness.Server = sp.GetRequiredService<ConsumerServer>();
            await harness.Server.StartAsync(CancellationToken.None);
            SafeRunner.Wait(() => harness.Consumer != null);
            return harness;
        }

        /// <summary>Plays one dispatcher worker handing a delivery to the consumer callback (off the test thread).</summary>
        public Task DeliverAsync(ulong deliveryTag, string value = null)
        {
            byte[] body = Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new TestMessage { Value = value }));
            return Task.Run(() => this.Consumer.HandleBasicDeliverAsync(
                consumerTag: ConsumerTag,
                deliveryTag: deliveryTag,
                redelivered: false,
                exchange: "e",
                routingKey: "r",
                properties: new BasicProperties().ToReadOnly(),
                body: new ReadOnlyMemory<byte>(body)));
        }

        public void VerifyNeverSettled(ulong deliveryTag)
        {
            this.ChannelMock.Verify(it => it.BasicAckAsync(deliveryTag, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            this.ChannelMock.Verify(it => it.BasicNackAsync(deliveryTag, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
            this.ChannelMock.Verify(it => it.BasicRejectAsync(deliveryTag, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    [Fact]
    public async Task StopAsync_WithoutDrain_ShouldNotProcessNorSettleDeliveriesDispatchedAfterStop()
    {
        int handled = 0;
        Harness harness = await Harness.StartAsync((TestMessage message) => Interlocked.Increment(ref handled), graceful: null);

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // A delivery the dispatcher still held when the consumer stopped.
        await harness.DeliverAsync(7).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, Volatile.Read(ref handled));
        harness.VerifyNeverSettled(7);
    }

    [Fact]
    public async Task StopAsync_WithDrain_ShouldNotProcessDeliveriesDispatchedAfterDrainCompleted()
    {
        int handled = 0;
        Harness harness = await Harness.StartAsync(
            (TestMessage message) => Interlocked.Increment(ref handled),
            options => options.WaitForInFlightMessages = true);

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        await harness.DeliverAsync(7).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(0, Volatile.Read(ref handled));
        harness.VerifyNeverSettled(7);
    }

    [Fact]
    public async Task StopAsync_WithDrain_ShouldNotCompleteWhileDeliveryIsStillQueuedInDispatcher()
    {
        // Regression: BasicCancelAsync returns when the cancel-ok is ENQUEUED in the dispatcher, behind deliveries
        // not yet handed to the consumer. The old drain polled an in-flight counter, which reads 0 between two
        // queued deliveries, and completed while D2 was still queued (D2 then ran after the channel close).
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handledTags = new System.Collections.Concurrent.ConcurrentQueue<string>();

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                if (message.Value == "first")
                {
                    firstStarted.TrySetResult();
                    await releaseFirst.Task.ConfigureAwait(false);
                }

                handledTags.Enqueue(message.Value);
            },
            options =>
            {
                options.WaitForInFlightMessages = true;
                options.DrainTimeout = TimeSpan.FromSeconds(30);
            },
            h => h.CancelOkOnBasicCancel = false);

        Task first = harness.DeliverAsync(1, "first");
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Task stopTask = harness.QueueConsumer.StopAsync(CancellationToken.None);

        // D1 finishes: the in-flight counter drops to 0 while D2 and the cancel-ok are still queued.
        releaseFirst.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        Task winner = await Task.WhenAny(stopTask, Task.Delay(TimeSpan.FromMilliseconds(500)));
        Assert.NotSame(stopTask, winner);

        // The dispatcher hands D2 and then the cancel-ok to the consumer, in FIFO order.
        await harness.DeliverAsync(2, "second").WaitAsync(TimeSpan.FromSeconds(30));
        await harness.Consumer.HandleBasicCancelOkAsync(ConsumerTag).WaitAsync(TimeSpan.FromSeconds(30));
        await stopTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(["first", "second"], handledTags.ToArray());
        harness.ChannelMock.Verify(it => it.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAndDispose_WhenHandlerIsStuck_ShouldAbandonItAndCloseChannelWithinBudget(bool synchronousHandler)
    {
        // Regression: the dispatcher callback awaited the handler without limit and the channel was disposed
        // synchronously (abort with CancellationToken.None). In RabbitMQ.Client 7 the channel.close-ok is processed
        // on the connection reader loop, which awaits the dispatcher workers: a stuck handler froze the whole
        // connection and hung the host's dispose forever.
        using var stuck = new ManualResetEventSlim(false);
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Delegate handler = synchronousHandler
            ? (TestMessage message) =>
            {
                started.TrySetResult();
                stuck.Wait();
            }
            : async Task (TestMessage message) =>
            {
                started.TrySetResult();
                await neverCompletes.Task.ConfigureAwait(false);
            };

        Harness harness = await Harness.StartAsync(handler, options => options.DrainTimeout = TimeSpan.FromMilliseconds(300));

        try
        {
            Task delivery = harness.DeliverAsync(1);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
            await harness.QueueConsumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

            // The dispatcher callback returned although the handler is still running: the worker is free.
            await delivery.WaitAsync(TimeSpan.FromSeconds(30));

            harness.ChannelMock.Verify(it => it.CloseAsync(200, It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Once);
            harness.ChannelMock.Verify(it => it.Dispose(), Times.Once);
            harness.VerifyNeverSettled(1);
        }
        finally
        {
            stuck.Set();
            neverCompletes.TrySetResult();
        }
    }

    [Fact]
    public async Task DisposeAsync_WithoutStop_ShouldWaitForAdmittedHandlerBeforeClosingChannel()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool closedWhileHandlerRunning = false;
        bool handlerFinished = false;

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
                Volatile.Write(ref handlerFinished, true);
            },
            graceful: null);
        _ = harness.ChannelMock.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => closedWhileHandlerRunning = !Volatile.Read(ref handlerFinished))
            .Returns(Task.CompletedTask);

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Task dispose = harness.QueueConsumer.DisposeAsync().AsTask();
        Task winner = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(dispose, winner);

        release.SetResult();
        await dispose.WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.False(closedWhileHandlerRunning);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopAsync_WhenHandlerHonorsTokenCanceledByStop_ShouldLeaveDeliveryUnsettled(bool synchronousHandler)
    {
        // Regression: the cancellation went through ResultForProcessFailure (default: nack without requeue), so our own
        // shutdown dead-lettered (or dropped) a message whose processing it had aborted.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Delegate handler = synchronousHandler
            ? (TestMessage message, CancellationToken cancellationToken) =>
            {
                started.TrySetResult();
                _ = cancellationToken.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
                cancellationToken.ThrowIfCancellationRequested();
            }
            : async Task (TestMessage message, CancellationToken cancellationToken) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            };

        Harness harness = await Harness.StartAsync(handler, options =>
        {
            options.CancelContextTokenOnStop = true;
            options.WaitForInFlightMessages = true;
            options.DrainTimeout = TimeSpan.FromSeconds(30);
        });

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        harness.VerifyNeverSettled(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handler_WhenUserCodeIsCanceledWithConsumerTokenIntact_ShouldStillRunProcessFailurePolicy(bool synchronousHandler)
    {
        // A cancellation that is not ours (user CTS, HttpClient timeout, ...) remains a processing failure.
        Delegate handler = synchronousHandler
            ? void (TestMessage message, CancellationToken cancellationToken) => throw new OperationCanceledException("user timeout")
            : async Task (TestMessage message, CancellationToken cancellationToken) =>
            {
                using var userCts = new CancellationTokenSource();
                await userCts.CancelAsync().ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, userCts.Token).ConfigureAwait(false);
            };

        Harness harness = await Harness.StartAsync(handler, graceful: null);

        await harness.DeliverAsync(1).WaitAsync(TimeSpan.FromSeconds(30));

        harness.ChannelMock.Verify(it => it.BasicNackAsync(1, false, false, It.IsAny<CancellationToken>()), Times.Once);
        harness.ChannelMock.Verify(it => it.BasicAckAsync(1, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DisposeAsync_WhenHandlerIgnoresCanceledTokenAndFinishesWithinBudget_ShouldAckWithLiveSettlementToken(bool withGracefulOptions)
    {
        // Regression (inverted): the dispose canceled the handler AND the settlement token before waiting for the
        // handlers, so a handler that finished within the budget could never ack and the message was redelivered.
        // Now only the handler token is canceled; the settlement token is bounded by the budget only.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? ackTokenCanceled = null;

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message, CancellationToken cancellationToken) =>
            {
                using CancellationTokenRegistration registration = cancellationToken.Register(() => tokenCanceled.TrySetResult());
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            withGracefulOptions ? options => options.DrainTimeout = TimeSpan.FromSeconds(30) : null);
        _ = harness.ChannelMock.Setup(it => it.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((ulong tag, bool multiple, CancellationToken cancellationToken) =>
            {
                ackTokenCanceled = cancellationToken.IsCancellationRequested;
                return cancellationToken.IsCancellationRequested ? ValueTask.FromCanceled(cancellationToken) : ValueTask.CompletedTask;
            });

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Task dispose = harness.QueueConsumer.DisposeAsync().AsTask();
        await tokenCanceled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        release.SetResult();

        await dispose.WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        harness.ChannelMock.Verify(it => it.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(ackTokenCanceled);
        harness.ChannelMock.Verify(it => it.BasicNackAsync(1, It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.ChannelMock.Verify(it => it.BasicRejectAsync(1, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StopAsync_WithoutGracefulOptions_ShouldWaitForAdmittedHandlerBeforeReturning()
    {
        // Regression: without WaitForInFlightMessages the stop returned at once and the wait happened in DisposeAsync,
        // which the container runs AFTER disposing the IConnection and the handlers' singletons.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            graceful: null);

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Task stop = harness.QueueConsumer.StopAsync(CancellationToken.None);
        Task winner = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromMilliseconds(300)));
        Assert.NotSame(stop, winner);

        release.SetResult();
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        // Settled during the stop, before any dispose.
        harness.ChannelMock.Verify(it => it.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task StopAsync_WhenHostTokenIsAlreadyCanceled_ShouldSendBasicCancelWithLiveTokenAndNotWait()
    {
        // Regression: the host token was linked into the BasicCancel token: already canceled, the basic.cancel was
        // never sent (the client checks the token first). The host token must only bound the WAIT.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool? cancelTokenCanceled = null;

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                started.TrySetResult();
                await release.Task.ConfigureAwait(false);
            },
            graceful: null);
        _ = harness.ChannelMock.Setup(it => it.BasicCancelAsync(ConsumerTag, false, It.IsAny<CancellationToken>()))
            .Returns((string tag, bool noWait, CancellationToken cancellationToken) =>
            {
                cancelTokenCanceled = cancellationToken.IsCancellationRequested;
                return harness.Consumer.HandleBasicCancelOkAsync(ConsumerTag);
            });

        try
        {
            Task delivery = harness.DeliverAsync(1);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // The default budget is 30s: a stop that waited for the running handler would not finish within 10s.
            await harness.QueueConsumer.StopAsync(new CancellationToken(canceled: true)).WaitAsync(TimeSpan.FromSeconds(10));

            harness.ChannelMock.Verify(it => it.BasicCancelAsync(ConsumerTag, false, It.IsAny<CancellationToken>()), Times.Once);
            Assert.False(cancelTokenCanceled);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task StopAsync_WithCancelContextTokenOnStopAndDrain_ShouldNotAdmitBufferedDeliveries()
    {
        // Regression: with CancelContextTokenOnStop + WaitForInFlightMessages the gate stayed open during the drain and
        // buffered deliveries ran their handlers with an already canceled token (wasted work, left unsettled anyway).
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                _ = Interlocked.Increment(ref handled);
                if (message.Value == "first")
                {
                    started.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                }
            },
            options =>
            {
                options.CancelContextTokenOnStop = true;
                options.WaitForInFlightMessages = true;
                options.DrainTimeout = TimeSpan.FromSeconds(30);
            },
            h => h.CancelOkOnBasicCancel = false);

        Task first = harness.DeliverAsync(1, "first");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Task stop = harness.QueueConsumer.StopAsync(CancellationToken.None);

        // A delivery still buffered in the dispatcher behind the one in progress.
        await harness.DeliverAsync(2, "second").WaitAsync(TimeSpan.FromSeconds(30));

        release.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(30));
        await harness.Consumer.HandleBasicCancelOkAsync(ConsumerTag).WaitAsync(TimeSpan.FromSeconds(30));
        await stop.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(1, Volatile.Read(ref handled));
        harness.VerifyNeverSettled(2);
    }

    [Fact]
    public async Task StopAsync_WhenConnectionWasLost_ShouldNotThrowAndShouldDetachConnectionHandlers()
    {
        Harness harness = await Harness.StartAsync((TestMessage message) => { }, graceful: null);
        _ = harness.ChannelMock.Setup(it => it.BasicCancelAsync(ConsumerTag, false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Library, 541, "connection lost")));

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        harness.ConnectionMock.VerifyRemove(it => it.ConnectionShutdownAsync -= It.IsAny<AsyncEventHandler<ShutdownEventArgs>>(), Times.Once);
        Assert.False(harness.QueueConsumer.IsConsuming);
    }

    [Fact]
    public async Task StartAsync_AfterStop_ShouldRejectRestart()
    {
        Harness harness = await Harness.StartAsync((TestMessage message) => { }, graceful: null);
        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.QueueConsumer.StartAsync(CancellationToken.None));

        harness.ChannelMock.Verify(it => it.BasicConsumeAsync(
            QueueName, false, It.IsAny<string>(), true, false,
            It.IsAny<IDictionary<string, object>>(),
            It.IsAny<IAsyncBasicConsumer>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StopAndDispose_WithDrainTimeoutAboveTimerLimit_ShouldClampInsteadOfThrowing()
    {
        // CancellationTokenSource.CancelAfter rejects delays above ~49.7 days.
        Harness harness = await Harness.StartAsync((TestMessage message) => { }, options => options.DrainTimeout = TimeSpan.FromDays(60));

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await harness.QueueConsumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        harness.ChannelMock.Verify(it => it.CloseAsync(200, It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StopAsync_WhenSynchronousHandlerWaitsOnCanceledTask_ShouldTreatAggregateCancellationAsShutdown()
    {
        // A synchronous handler that blocks with Task.Wait() surfaces the cancellation as AggregateException(TaskCanceledException).
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Harness harness = await Harness.StartAsync(
            (TestMessage message, CancellationToken cancellationToken) =>
            {
                started.TrySetResult();
                Task.Delay(Timeout.Infinite, cancellationToken).Wait();
            },
            options =>
            {
                options.CancelContextTokenOnStop = true;
                options.DrainTimeout = TimeSpan.FromSeconds(30);
            });

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        harness.VerifyNeverSettled(1);
    }

    [Fact]
    public async Task AbandonedHandler_WhenItFinishesAfterTheAbort_ShouldNotSettleNorLogErrors()
    {
        // Regression: the late settlement of an abandoned handler failed on the closed channel (AlreadyClosed), was
        // logged as an Error, ran the failure policy (nack), which failed and was logged as a second Error.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Harness harness = await Harness.StartAsync(
            async Task (TestMessage message) =>
            {
                started.TrySetResult();
                try
                {
                    await release.Task.ConfigureAwait(false);
                }
                finally
                {
                    finished.TrySetResult();
                }
            },
            options => options.DrainTimeout = TimeSpan.FromMilliseconds(300));
        var closed = new AlreadyClosedException(new ShutdownEventArgs(ShutdownInitiator.Application, 200, "Goodbye"));
        _ = harness.ChannelMock.Setup(it => it.BasicAckAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromException(closed));
        _ = harness.ChannelMock.Setup(it => it.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(ValueTask.FromException(closed));

        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await harness.QueueConsumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        release.SetResult();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await WaitUntilAsync(() => harness.Logs.Entries.Any(entry => entry.EventId.Id == 20));

        harness.VerifyNeverSettled(1);
        Assert.DoesNotContain(harness.Logs.Entries, entry => entry.Level >= LogLevel.Error);
        Assert.Contains(harness.Logs.Entries, entry => entry.EventId.Id == 17);
    }

    [Fact]
    public async Task DisposeAsync_WhenBrokerNeverConfirmsTheClose_ShouldReturnAfterCloseReserve()
    {
        // Regression: the close was awaited with the abort token, which RabbitMQ.Client only honors for the final
        // dispatcher wait: an unanswered channel.close held the dispose (ContinuationTimeout; forever in this mock).
        var neverCompletes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Harness harness = await Harness.StartAsync((TestMessage message) => { }, options => options.DrainTimeout = TimeSpan.FromSeconds(1));
        _ = harness.ChannelMock.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(neverCompletes.Task);

        await harness.QueueConsumer.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));
        await harness.QueueConsumer.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Contains(harness.Logs.Entries, entry => entry.EventId.Id == 22);
        harness.ChannelMock.Verify(it => it.Dispose(), Times.Never);
    }

    private sealed class BodyCapturingResult(TaskCompletionSource<byte[]> captured) : IAmqpResult
    {
        public Task ExecuteAsync(IAmqpContext context)
        {
            // Like Forward/Reply/RequeueToTail: the settlement reads Request.Body.
            captured.TrySetResult(context.Request.Body.ToArray());
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Delivery_BodyCopy_ShouldStayValidThroughTheSettlement(bool asynchronousHandler)
    {
        // The body is a pooled copy returned only after the settlement; the client's own buffer is reused as soon as
        // the callback returns (simulated by scribbling over it).
        var captured = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Delegate handler = asynchronousHandler
            ? async Task<IAmqpResult> (TestMessage message) =>
            {
                await Task.Yield();
                return new BodyCapturingResult(captured);
            }
            : IAmqpResult (TestMessage message) => new BodyCapturingResult(captured);

        Harness harness = await Harness.StartAsync(handler, graceful: null);

        byte[] clientBuffer = Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new TestMessage { Value = "payload" }));
        byte[] expected = clientBuffer.ToArray();
        await Task.Run(async () =>
        {
            await harness.Consumer.HandleBasicDeliverAsync(ConsumerTag, 1, false, "e", "r", new BasicProperties().ToReadOnly(), new ReadOnlyMemory<byte>(clientBuffer));
            Array.Fill(clientBuffer, (byte)'x');
        }).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(expected, await captured.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }
    }
}

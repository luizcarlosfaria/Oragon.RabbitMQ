using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Oragon.RabbitMQ.Consumer;
using Oragon.RabbitMQ.Consumer.Actions;
using Oragon.RabbitMQ.Consumer.DynamicQueues;
using Oragon.RabbitMQ.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Oragon.RabbitMQ.UnitTests.Oragon_RabbitMQ;

/// <summary>
/// Graceful shutdown model of <see cref="DynamicQueueConsumer"/>: stop rules only request a stop, the in-flight
/// messages finish and settle, idle measures idleness, and the remaining count happens after the close.
/// </summary>
public class DynamicQueueConsumerGracefulShutdownTests
{
    private const string QueueName = "attention-queue";

    [Fact]
    public async Task ConsumeAsync_WhenMessageIsSlowerThanIdleTimeout_ShouldNotStopWhileProcessing()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 1, holdConsumeOk: true);
        var handlerFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            IdleTimeout = TimeSpan.FromMilliseconds(150),
            OnMessageAsync = async (message, context) =>
            {
                // Held by the test, not by a timer: the handler is guaranteed to be running during the whole window.
                await releaseHandler.Task.WaitAsync(context.CancellationToken);
                handlerFinished.SetResult();
                return AmqpResults.Ack();
            },
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        Task deliveryTask = harness.DeliverAsync(1);
        harness.ReleaseConsumeOk();

        // Assert: several idle periods elapse during the handler, but the window stays open (starvation can only
        // delay an idle stop, never anticipate it).
        await Task.Delay(TimeSpan.FromMilliseconds(450));
        Assert.False(consumeTask.IsCompleted);
        Assert.Null(harness.BasicCancelAt);
        releaseHandler.SetResult();

        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await deliveryTask.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(handlerFinished.Task.IsCompleted);
        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        Assert.Equal(1, result.MessagesAcked);
        Assert.False(result.InFlightDrainTimedOut);
    }

    [Fact]
    public async Task ConsumeAsync_WhenMessageFinishes_ShouldCountIdleFromEndOfProcessingNotFromDelivery()
    {
        // Arrange
        TimeSpan idleTimeout = TimeSpan.FromMilliseconds(300);
        using var harness = new Harness(initialReadyCount: 1, holdConsumeOk: true);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            IdleTimeout = idleTimeout,
            OnMessageAsync = async (message, context) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), context.CancellationToken);
                return AmqpResults.Ack();
            },
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        TimeSpan deliveredAt = harness.Clock.Elapsed;
        Task deliveryTask = harness.DeliverAsync(1);
        harness.ReleaseConsumeOk();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await deliveryTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the window closes IdleTimeout after the END of the settlement (ack), not after the delivery.
        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        TimeSpan ackAt = Assert.Single(harness.AckedAt.Values);
        TimeSpan cancelAt = harness.BasicCancelAt.Value;
        Assert.True(cancelAt - ackAt >= idleTimeout - TimeSpan.FromMilliseconds(30), $"Window closed {(cancelAt - ackAt).TotalMilliseconds}ms after the ack.");
        Assert.True(cancelAt - deliveredAt >= TimeSpan.FromMilliseconds(500) + idleTimeout - TimeSpan.FromMilliseconds(30));
    }

    [Fact]
    public async Task ConsumeAsync_WhenTwoMessagesRunConcurrently_ShouldStartIdleOnlyWhenBothFinish()
    {
        // Arrange
        TimeSpan idleTimeout = TimeSpan.FromMilliseconds(200);
        using var harness = new Harness(initialReadyCount: 2, holdConsumeOk: true);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            IdleTimeout = idleTimeout,
            MaxLocalConcurrency = 2,
            PrefetchCount = 2,
            OnMessageAsync = async (message, context) =>
            {
                await (context.Request.DeliveryTag == 1 ? releaseFirst.Task : releaseSecond.Task);
                return AmqpResults.Ack();
            },
        });

        // Act: both messages in flight; the first one finishes while the second is still running.
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        Task first = harness.DeliverAsync(1);
        Task second = harness.DeliverAsync(2);
        harness.ReleaseConsumeOk();

        releaseFirst.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: well over one idle period after the first message ended, the window is still open
        // (in-flight did not return to zero). Starvation can only delay an idle stop, never anticipate it.
        await Task.Delay(idleTimeout * 3);
        Assert.False(consumeTask.IsCompleted);
        Assert.Null(harness.BasicCancelAt);

        releaseSecond.SetResult();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await second.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        Assert.Equal(2, result.MessagesAcked);
        Assert.True(harness.BasicCancelAt.Value - harness.AckedAt[2] >= idleTimeout - TimeSpan.FromMilliseconds(30), "Idle must count from the end of the LAST in-flight message.");
    }

    [Fact]
    public async Task ConsumeAsync_WhenMaxMessagesIsReachedByOneMessage_ShouldNotCancelSiblingInFlight()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 5);
        var siblingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool siblingTokenCanceled = false;
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 2,
            MaxLocalConcurrency = 2,
            PrefetchCount = 2,
            ShutdownBudget = TimeSpan.FromSeconds(10),
            OnMessageAsync = async (message, context) =>
            {
                if (context.Request.DeliveryTag == 1)
                {
                    siblingStarted.SetResult();
                    await releaseSibling.Task.WaitAsync(context.CancellationToken);
                    siblingTokenCanceled = context.CancellationToken.IsCancellationRequested;
                }

                return AmqpResults.Ack();
            },
        });

        // Act: delivery 1 is slow; delivery 2 reaches MaxMessages and settles first.
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        Task first = harness.DeliverAsync(1);
        await siblingStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await harness.DeliverAsync(2).WaitAsync(TimeSpan.FromSeconds(30));

        // The stop was requested (consumer canceled) but the cycle waits for the sibling.
        await Harness.WaitUntilAsync(() => harness.BasicCancelAt.HasValue);
        await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.False(consumeTask.IsCompleted);

        releaseSibling.SetResult();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.MaxMessagesReached, result.Status);
        Assert.False(siblingTokenCanceled);
        Assert.False(result.InFlightDrainTimedOut);
        Assert.Equal(2, result.MessagesReceived);
        Assert.Equal(2, result.MessagesAcked);
        harness.Channel.Verify(it => it.BasicAckAsync(1, false, It.IsAny<CancellationToken>()), Times.Once);
        harness.Channel.Verify(it => it.BasicAckAsync(2, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ConsumeAsync_WhenDeliveryArrivesAfterStop_ShouldNotInvokeHandlerNorSettleNorCountIt()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 3);
        var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handlerInvocations = 0;
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxLocalConcurrency = 2,
            PrefetchCount = 2,
            OnMessageAsync = async (message, context) =>
            {
                _ = Interlocked.Increment(ref handlerInvocations);
                handlerStarted.TrySetResult();
                await releaseHandler.Task;
                return AmqpResults.Ack();
            },
        });

        using var cts = new CancellationTokenSource();

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, cts.Token);
        await harness.WaitForConsumerAsync();
        Task first = harness.DeliverAsync(1);
        await handlerStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await cts.CancelAsync();
        await Harness.WaitUntilAsync(() => harness.BasicCancelAt.HasValue);

        // Buffered delivery received after the stop.
        await harness.DeliverAsync(2).WaitAsync(TimeSpan.FromSeconds(30));

        releaseHandler.SetResult();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await first.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
        Assert.Equal(1, handlerInvocations);
        Assert.Equal(1, result.MessagesReceived);
        Assert.Equal(1, result.MessagesAcked);
        harness.Channel.Verify(it => it.BasicAckAsync(2, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Channel.Verify(it => it.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Channel.Verify(it => it.BasicRejectAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConsumeAsync_WhenCycleEnds_ShouldCloseChannelBeforeCountingRemainingOnNewChannel()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 3, separateCountChannel: true, remainingReadyCount: 7);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        await harness.DeliverAsync(1);
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(7, result.RemainingReadyCount);
        Assert.True(result.HasPendingWork);
        Assert.Equal(["consumption-channel-closed", "count-channel-declare-passive", "count-channel-closed"], harness.Events.ToArray());
        harness.Channel.Verify(it => it.QueueDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()), Times.Once);
        harness.Connection.Verify(it => it.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ConsumeAsync_WhenRemainingCountFindsQueueDeleted_ShouldReportZero()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 1, separateCountChannel: true, countThrowsNotFound: true);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        await harness.DeliverAsync(1);
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(0, result.RemainingReadyCount);
        Assert.False(result.HasPendingWork);
    }

    [Fact]
    public async Task ConsumeAsync_WhenNoChannelFactory_ShouldCreateChannelWithDispatchConcurrencyEqualToMaxLocalConcurrency()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 0);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxLocalConcurrency = 4,
            IdleTimeout = TimeSpan.FromMilliseconds(10),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None);

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        CreateChannelOptions options = harness.ChannelOptions.First();
        Assert.Equal((ushort)4, options.ConsumerDispatchConcurrency);
    }

    [Theory]
    [InlineData(50, 3, 3)]
    [InlineData(2, 3, 2)]
    [InlineData(50, 100000, 50)]
    public async Task ConsumeAsync_WhenMaxMessagesIsSet_ShouldClampPrefetchToMaxMessages(int prefetch, int maxMessages, int expectedPrefetch)
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 0);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            PrefetchCount = (ushort)prefetch,
            MaxMessages = maxMessages,
            IdleTimeout = TimeSpan.FromMilliseconds(10),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        _ = await harness.Consumer.ConsumeAsync(request, CancellationToken.None);

        // Assert
        harness.Channel.Verify(it => it.BasicQosAsync(0, (ushort)expectedPrefetch, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ConsumeAsync_WhenBrokerCancelsConsumer_ShouldReturnInterruptedWithBrokerCanceledFlag()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 0);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 10,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        await harness.CapturedConsumer.HandleBasicCancelAsync("consumer-tag");
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
        Assert.True(result.BrokerCanceledConsumer);
        Assert.True(result.HasPendingWork);
    }

    [Fact]
    public async Task ConsumeAsync_WhenOwnCancelOkIsReceived_ShouldNotFlagBrokerCancellation()
    {
        // Arrange: our BasicCancelAsync is answered with cancel-ok, which raises UnregisteredAsync as well.
        using var harness = new Harness(initialReadyCount: 0, raiseCancelOkOnBasicCancel: true);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            IdleTimeout = TimeSpan.FromMilliseconds(30),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        Assert.False(result.BrokerCanceledConsumer);
        Assert.True(harness.CancelOkRaised);
    }

    [Fact]
    public async Task ConsumeAsync_WhenCleanChannelShutdownIsObserved_ShouldStopTheCycleAsInterrupted()
    {
        // Regression (inverted): a reply code 200 shutdown (the owner of a shared connection closing it with
        // "Goodbye") was ignored, and a cycle bounded only by MaxMessages waited forever on a dead channel.
        using var harness = new Harness(initialReadyCount: 0);
        int handlerInvocations = 0;
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            OnMessageAsync = (message, context) =>
            {
                _ = Interlocked.Increment(ref handlerInvocations);
                return Task.FromResult<IAmqpResult>(AmqpResults.Ack());
            },
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        await harness.CapturedConsumer.HandleChannelShutdownAsync(this, new ShutdownEventArgs(ShutdownInitiator.Application, 200, "Goodbye"));
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // A delivery reaching the callback after the shutdown is never processed.
        await harness.DeliverAsync(1);

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
        Assert.False(result.BrokerCanceledConsumer);
        Assert.True(result.HasPendingWork);
        Assert.Equal(0, result.MessagesReceived);
        Assert.Equal(0, Volatile.Read(ref handlerInvocations));
    }

    [Fact]
    public async Task ConsumeAsync_WhenHandlerBlocksAfterItsFirstAwait_ShouldFreeTheDispatcherCallbackWhenBudgetIsExhausted()
    {
        // Handlers start inline on the dispatcher callback (no per-message thread hop). Once the handler yields, even
        // blocking synchronously afterwards, the callback can abandon it at the end of the budget. (A handler that
        // blocks BEFORE its first await cannot be abandoned; that is the documented caveat of OnMessageAsync.)
        using var harness = new Harness(initialReadyCount: 1);
        using var stuck = new ManualResetEventSlim(false);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            ShutdownBudget = TimeSpan.FromMilliseconds(300),
            OnMessageAsync = async (message, context) =>
            {
                await Task.Yield();
                started.TrySetResult();
                stuck.Wait();
                return AmqpResults.Ack();
            },
        });

        using var cts = new CancellationTokenSource();
        try
        {
            // Act
            Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, cts.Token);
            await harness.WaitForConsumerAsync();
            Task delivery = Task.Run(() => harness.DeliverAsync(1));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await cts.CancelAsync();

            DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

            // Assert: the dispatcher callback returned while the handler is still blocked.
            await delivery.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(stuck.IsSet);
            Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
            Assert.True(result.InFlightDrainTimedOut);
            harness.Channel.Verify(it => it.BasicAckAsync(1, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            stuck.Set();
        }
    }

    [Fact]
    public async Task ConsumeAsync_WhenBasicConsumeIsRefusedWith403_ShouldReturnFaultedWithPendingWork()
    {
        // Regression: every OperationInterruptedException of the setup became QueueMissing (HasPendingWork == false),
        // so an exclusive-consumer or access-refused error left the backlog unattended.
        using var harness = new Harness(initialReadyCount: 3);
        var refused = new global::RabbitMQ.Client.Exceptions.OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 403, "ACCESS_REFUSED - queue in exclusive use"));
        _ = harness.Channel.Setup(it => it.BasicConsumeAsync(QueueName, false, string.Empty, true, false, null, It.IsAny<IAsyncBasicConsumer>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(refused);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Faulted, result.Status);
        Assert.Same(refused, result.Exception);
        Assert.True(result.HasPendingWork);
    }

    [Fact]
    public async Task ConsumeAsync_WhenPassiveDeclareReturns404_ShouldReturnQueueMissing()
    {
        using var harness = new Harness(initialReadyCount: 3);
        _ = harness.Channel.Setup(it => it.QueueDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new global::RabbitMQ.Client.Exceptions.OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND")));
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(DynamicQueueConsumeStatus.QueueMissing, result.Status);
        Assert.False(result.HasPendingWork);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConsumeAsync_WhenConnectionOrChannelCannotBeObtained_ShouldReturnFaultedAndRunAfterStopOnce(bool connectionFails)
    {
        // Regression: ResolveConnectionAsync/CreateChannelAsync ran outside the result mapping: the exception escaped
        // to the caller and AfterStopAsync (e.g. a lease release) never ran.
        using var harness = new Harness(initialReadyCount: 0);
        var failure = new InvalidOperationException("broker unreachable");
        if (!connectionFails)
        {
            _ = harness.Connection.Setup(it => it.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(failure);
        }

        int afterStopCalls = 0;
        DynamicQueueConsumeResult hookResult = null;
        DynamicQueueConsumeRequest<string> request = new()
        {
            QueueName = QueueName,
            Connection = connectionFails ? null : harness.Connection.Object,
            ConnectionFactory = connectionFails ? (_, _) => ValueTask.FromException<IConnection>(failure) : null,
            MaxMessages = 1,
            AfterStopAsync = (context, cancellationToken) =>
            {
                _ = Interlocked.Increment(ref afterStopCalls);
                hookResult = context.Result;
                return ValueTask.CompletedTask;
            },
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        };

        // Act
        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Faulted, result.Status);
        Assert.Same(failure, result.Exception);
        Assert.True(result.HasPendingWork);
        Assert.Equal(1, afterStopCalls);
        Assert.Same(result, hookResult);
    }

    [Fact]
    public async Task ConsumeAsync_WhenAbandonedHandlerFailsAfterTheBudget_ShouldNotReportItsFailure()
    {
        // Regression: an abandoned processing that failed after the drain timeout still called SetFailure, so the
        // result carried an Exception with a non-Faulted status. Its failure is a consequence of the abort.
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handlerThrew = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var harness = new Harness(initialReadyCount: 1);

        // The handler fails while the channel is being closed, i.e. before the result is built.
        _ = harness.Channel.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                releaseHandler.TrySetResult();
                await handlerThrew.Task.WaitAsync(TimeSpan.FromSeconds(30));
                await Task.Delay(TimeSpan.FromMilliseconds(200));
            });
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            ShutdownBudget = TimeSpan.FromSeconds(3),
            OnMessageAsync = async (message, context) =>
            {
                started.TrySetResult();
                await releaseHandler.Task; // ignores the token on purpose
                handlerThrew.TrySetResult();
                throw new InvalidOperationException("late failure");
            },
        });

        using var cts = new CancellationTokenSource();

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, cts.Token);
        await harness.WaitForConsumerAsync();
        Task delivery = harness.DeliverAsync(1);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await cts.CancelAsync();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await delivery.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
        Assert.True(result.InFlightDrainTimedOut);
        Assert.Null(result.Exception);
        harness.Channel.Verify(it => it.BasicNackAsync(It.IsAny<ulong>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConsumeAsync_WhenBrokerNeverConfirmsTheClose_ShouldStillReturnWithinTheBudget()
    {
        // Regression: the close was bounded only by the client's ContinuationTimeout (forever in this mock), so
        // MaxCycleDuration (MaxDuration + ShutdownBudget) was not an upper bound.
        var neverCompletes = new TaskCompletionSource();
        using var harness = new Harness(initialReadyCount: 0, consumptionCloseCompletion: neverCompletes);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxDuration = TimeSpan.FromMilliseconds(100),
            ShutdownBudget = TimeSpan.FromSeconds(1),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        DynamicQueueConsumeResult result = await harness.Consumer.ConsumeAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the close was attempted and abandoned at the end of the budget.
        Assert.Equal(DynamicQueueConsumeStatus.MaxDurationReached, result.Status);
        Assert.True(harness.Events.Contains("consumption-channel-closed"));
        harness.Channel.Verify(it => it.Dispose(), Times.Never);
    }

    [Fact]
    public async Task ConsumeAsync_WhenAfterStopHookIsConfigured_ShouldInvokeItOnceAfterChannelClose()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 1);
        int afterStopCalls = 0;
        bool channelClosedBeforeHook = false;
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxMessages = 1,
            AfterStopAsync = (context, cancellationToken) =>
            {
                _ = Interlocked.Increment(ref afterStopCalls);
                channelClosedBeforeHook = harness.Events.Contains("consumption-channel-closed");
                return ValueTask.CompletedTask;
            },
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, CancellationToken.None);
        await harness.WaitForConsumerAsync();
        await harness.DeliverAsync(1);
        _ = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert
        Assert.Equal(1, afterStopCalls);
        Assert.True(channelClosedBeforeHook);
    }

    [Fact]
    public async Task ConsumeAsync_WhenCallerRequestsGracefulStop_ShouldGiveAfterStopHookANoneToken()
    {
        // Arrange
        using var harness = new Harness(initialReadyCount: 0);
        CancellationToken hookToken = new(canceled: true);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            AfterStopAsync = (context, cancellationToken) =>
            {
                hookToken = cancellationToken;
                return ValueTask.CompletedTask;
            },
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        using var cts = new CancellationTokenSource();

        // Act
        Task<DynamicQueueConsumeResult> consumeTask = harness.Consumer.ConsumeAsync(request, cts.Token);
        await harness.WaitForConsumerAsync();
        await cts.CancelAsync();
        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert: the caller's (canceled) token is NOT forwarded; the hook always runs with CancellationToken.None.
        Assert.Equal(DynamicQueueConsumeStatus.Interrupted, result.Status);
        Assert.False(hookToken.IsCancellationRequested);
        Assert.False(hookToken.CanBeCanceled);
    }

    [Fact]
    public async Task ConsumeAsync_WhenChannelCloseCompletesOnClientThread_ShouldNotRunCallerContinuationInline()
    {
        // Regression (proven with a hang dump against a real broker): Channel.CloseAsync completes when the channel's
        // dispatcher worker completes, which runs continuations inline on the worker thread; the connection reader
        // loop awaits that same worker AFTER us. Running the rest of the cycle and the caller's continuation inline
        // let a caller's synchronous wait (disposing another channel) block the reader loop forever.
        var closeCompletion = new TaskCompletionSource();
        using var harness = new Harness(initialReadyCount: 0, separateCountChannel: true, consumptionCloseCompletion: closeCompletion);
        DynamicQueueConsumeRequest<string> request = harness.Request(new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            IdleTimeout = TimeSpan.FromMilliseconds(20),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        });

        using var releaseCaller = new ManualResetEventSlim(false);

        // Started without a SynchronizationContext (like a generic host or the test host in the hang dump): with
        // one, ConfigureAwait(true) would post continuations to it and hide the inline execution.
        Task<DynamicQueueConsumeResult> consumeTask = Task.Run(() => harness.Consumer.ConsumeAsync(request, CancellationToken.None));

        // The caller's continuation blocks synchronously, like a sync IChannel.Dispose after the await.
        Task callerBlocked = consumeTask.ContinueWith(_ => releaseCaller.Wait(TimeSpan.FromSeconds(30)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        await Harness.WaitUntilAsync(() => harness.Events.Contains("consumption-channel-closed"));

        try
        {
            // Plays the client's dispatcher worker completing: it must get its thread back immediately. Without the
            // fix, SetResult itself runs the rest of the cycle and the blocking caller continuation, and never returns.
            Task workerCompletion = Task.Run(() => closeCompletion.SetResult());
            await workerCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            // Released before awaiting consumeTask: its continuations run in registration order, so the blocking
            // one (registered first) would otherwise delay ours.
            releaseCaller.Set();
        }

        DynamicQueueConsumeResult result = await consumeTask.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(DynamicQueueConsumeStatus.IdleTimeoutReached, result.Status);
        await callerBlocked.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void MaxCycleDuration_ShouldBeMaxDurationPlusShutdownBudget()
    {
        var withDuration = new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            MaxDuration = TimeSpan.FromSeconds(60),
            ShutdownBudget = TimeSpan.FromSeconds(20),
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        };
        var withoutDuration = new DynamicQueueConsumeRequest<string>
        {
            QueueName = QueueName,
            OnMessageAsync = (message, context) => Task.FromResult<IAmqpResult>(AmqpResults.Ack()),
        };

        Assert.Equal(TimeSpan.FromSeconds(80), withDuration.MaxCycleDuration);
        Assert.Null(withoutDuration.MaxCycleDuration);
        Assert.Equal(TimeSpan.FromSeconds(30), withoutDuration.ShutdownBudget);
    }

    [Theory]
    [InlineData(DynamicQueueConsumeStatus.Completed, 0L, false, false)]
    [InlineData(DynamicQueueConsumeStatus.MaxMessagesReached, 3L, false, true)]
    [InlineData(DynamicQueueConsumeStatus.MaxMessagesReached, null, false, true)]
    [InlineData(DynamicQueueConsumeStatus.IdleTimeoutReached, 0L, true, true)]
    [InlineData(DynamicQueueConsumeStatus.Empty, 0L, false, false)]
    [InlineData(DynamicQueueConsumeStatus.Interrupted, 0L, false, true)]
    [InlineData(DynamicQueueConsumeStatus.Deferred, 0L, false, true)]
    [InlineData(DynamicQueueConsumeStatus.Skipped, 5L, false, false)]
    [InlineData(DynamicQueueConsumeStatus.QueueMissing, null, false, false)]
    [InlineData(DynamicQueueConsumeStatus.Faulted, null, false, true)]
    [InlineData(DynamicQueueConsumeStatus.Faulted, 0L, false, false)]
    public void HasPendingWork_ShouldFollowDocumentedRule(DynamicQueueConsumeStatus status, long? remaining, bool drainTimedOut, bool expected)
    {
        var result = new DynamicQueueConsumeResult
        {
            Status = status,
            QueueName = QueueName,
            RemainingReadyCount = remaining,
            InFlightDrainTimedOut = drainTimedOut,
        };

        Assert.Equal(expected, result.HasPendingWork);
    }

    /// <summary>
    /// Mocked connection/channel pair. Records the instants of acks and of the consumer cancellation (the moment the
    /// window closes) and the ordering of close/count operations.
    /// </summary>
    private sealed class Harness : IDisposable
    {
        private readonly ServiceProvider services;
        private readonly TaskCompletionSource consumeOk = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Harness(
            uint initialReadyCount,
            bool separateCountChannel = false,
            uint remainingReadyCount = 0,
            bool countThrowsNotFound = false,
            bool raiseCancelOkOnBasicCancel = false,
            bool holdConsumeOk = false,
            TaskCompletionSource consumptionCloseCompletion = null)
        {
            var serializerMock = new Mock<IAmqpSerializer>();
            _ = serializerMock.Setup(it => it.Deserialize<string>(It.IsAny<BasicDeliverEventArgs>())).Returns("message");

            this.services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(serializerMock.Object)
                .BuildServiceProvider();

            this.Channel = new Mock<IChannel>();
            var declares = this.Channel.SetupSequence(it => it.QueueDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new QueueDeclareOk(QueueName, initialReadyCount, 0));
            if (!separateCountChannel)
            {
                _ = declares.ReturnsAsync(new QueueDeclareOk(QueueName, remainingReadyCount, 0));
            }

            _ = this.Channel.Setup(it => it.BasicConsumeAsync(
                    QueueName,
                    false,
                    string.Empty,
                    true,
                    false,
                    null,
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, bool, string, bool, bool, IDictionary<string, object>, IAsyncBasicConsumer, CancellationToken>((_, _, _, _, _, _, consumer, _) =>
                {
                    this.CapturedConsumer = Assert.IsType<AsyncEventingBasicConsumer>(consumer);
                })
                .Returns(() => holdConsumeOk
                    ? this.consumeOk.Task.ContinueWith(_ => "consumer-tag", CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default)
                    : Task.FromResult("consumer-tag"));
            _ = this.Channel.Setup(it => it.BasicCancelAsync("consumer-tag", false, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    this.BasicCancelAt ??= this.Clock.Elapsed;
                    if (raiseCancelOkOnBasicCancel)
                    {
                        await this.CapturedConsumer.HandleBasicCancelOkAsync("consumer-tag");
                        this.CancelOkRaised = true;
                    }
                });
            _ = this.Channel.Setup(it => it.BasicAckAsync(It.IsAny<ulong>(), false, It.IsAny<CancellationToken>()))
                .Callback<ulong, bool, CancellationToken>((tag, _, _) => this.AckedAt[tag] = this.Clock.Elapsed)
                .Returns(ValueTask.CompletedTask);
            _ = this.Channel.SetupGet(it => it.IsOpen).Returns(true);
            _ = this.Channel.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback(() => this.Events.Enqueue("consumption-channel-closed"))
                .Returns(() => consumptionCloseCompletion?.Task ?? Task.CompletedTask);

            this.CountChannel = new Mock<IChannel>();
            if (countThrowsNotFound)
            {
                _ = this.CountChannel.Setup(it => it.QueueDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()))
                    .Callback(() => this.Events.Enqueue("count-channel-declare-passive"))
                    .ThrowsAsync(new global::RabbitMQ.Client.Exceptions.OperationInterruptedException(new ShutdownEventArgs(ShutdownInitiator.Peer, 404, "NOT_FOUND")));
            }
            else
            {
                _ = this.CountChannel.Setup(it => it.QueueDeclarePassiveAsync(QueueName, It.IsAny<CancellationToken>()))
                    .Callback(() => this.Events.Enqueue("count-channel-declare-passive"))
                    .ReturnsAsync(new QueueDeclareOk(QueueName, remainingReadyCount, 0));
            }

            _ = this.CountChannel.SetupGet(it => it.IsOpen).Returns(!countThrowsNotFound);
            _ = this.CountChannel.Setup(it => it.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
                .Callback(() => this.Events.Enqueue("count-channel-closed"))
                .Returns(Task.CompletedTask);

            int channelsCreated = 0;
            this.Connection = new Mock<IConnection>();
            _ = this.Connection.Setup(it => it.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
                .Returns<CreateChannelOptions, CancellationToken>((options, _) =>
                {
                    this.ChannelOptions.Enqueue(options);
                    bool isFirst = Interlocked.Increment(ref channelsCreated) == 1;
                    return Task.FromResult(isFirst || !separateCountChannel ? this.Channel.Object : this.CountChannel.Object);
                });

            this.Consumer = new DynamicQueueConsumer(this.services, new AmqpContextAccessor());
        }

        public Stopwatch Clock { get; } = Stopwatch.StartNew();

        public Mock<IChannel> Channel { get; }

        public Mock<IChannel> CountChannel { get; }

        public Mock<IConnection> Connection { get; }

        public DynamicQueueConsumer Consumer { get; }

        public AsyncEventingBasicConsumer CapturedConsumer { get; private set; }

        public ConcurrentDictionary<ulong, TimeSpan> AckedAt { get; } = new();

        public ConcurrentQueue<string> Events { get; } = new();

        public ConcurrentQueue<CreateChannelOptions> ChannelOptions { get; } = new();

        public TimeSpan? BasicCancelAt { get; private set; }

        public bool CancelOkRaised { get; private set; }

        public DynamicQueueConsumeRequest<string> Request(DynamicQueueConsumeRequest<string> request) => new()
        {
            QueueName = request.QueueName,
            Connection = this.Connection.Object,
            PrefetchCount = request.PrefetchCount,
            MaxMessages = request.MaxMessages,
            MaxDuration = request.MaxDuration,
            IdleTimeout = request.IdleTimeout,
            StopAfterInitialQueueLength = request.StopAfterInitialQueueLength,
            MaxLocalConcurrency = request.MaxLocalConcurrency,
            ShutdownBudget = request.ShutdownBudget,
            BeforeStartAsync = request.BeforeStartAsync,
            AfterStopAsync = request.AfterStopAsync,
            OnMessageAsync = request.OnMessageAsync,
        };

        /// <summary>
        /// Completes the held BasicConsumeAsync. Deliveries made before this call are in flight when the cycle
        /// arms its timers, so a starved thread pool can never fire a stop rule before the first delivery.
        /// </summary>
        public void ReleaseConsumeOk() => this.consumeOk.TrySetResult();

        public Task WaitForConsumerAsync() => WaitUntilAsync(() => this.CapturedConsumer != null);

        public Task DeliverAsync(ulong deliveryTag) => this.CapturedConsumer.HandleBasicDeliverAsync(
            consumerTag: "consumer-tag",
            deliveryTag: deliveryTag,
            redelivered: false,
            exchange: string.Empty,
            routingKey: QueueName,
            properties: Mock.Of<IReadOnlyBasicProperties>(),
            body: ReadOnlyMemory<byte>.Empty);

        public static async Task WaitUntilAsync(Func<bool> condition)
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

        public void Dispose() => this.services.Dispose();
    }
}

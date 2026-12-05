using Moq;
using Oragon.RabbitMQ.Consumer;
using Oragon.RabbitMQ.Consumer.Actions;
using Oragon.RabbitMQ.Serialization;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Oragon.RabbitMQ.UnitTests.Oragon_RabbitMQ_Consumer_Actions;

public class TemporaryChannelCloseTests
{
    public static TheoryData<string> Results => new() { "forward", "reply", "requeue-to-tail" };

    [Theory]
    [MemberData(nameof(Results))]
    public async Task ExecuteAsync_WhenTemporaryChannelCloseCompletesOnClientThread_ShouldNotRunCallerContinuationInline(string kind)
    {
        // Regression: RabbitMQ.Client 7.x completes Channel.CloseAsync when the channel's dispatcher worker task
        // completes, running continuations inline on the worker thread, possibly ahead of the connection reader loop
        // that awaits the same task. These results run inside the consumer callback: continuing inline hands that
        // thread to the rest of the pipeline and to the next handler, and a synchronous wait there (e.g. a sync
        // handler doing sync-over-async on the same connection) blocks the reader loop forever.
        var closeCompletion = new TaskCompletionSource(); // no RunContinuationsAsynchronously: plays the client worker
        using var closeRequested = new ManualResetEventSlim(false);
        using var releaseCaller = new ManualResetEventSlim(false);
        (IAmqpResult result, IAmqpContext context) = Build(kind, closeCompletion.Task, closeRequested);

        // No SynchronizationContext (like the consumer dispatcher thread): ConfigureAwait(true) would otherwise post.
        Task executeTask = Task.Run(() => result.ExecuteAsync(context));

        // The pipeline continuation blocks synchronously, like a sync handler running next on the same thread.
        Task callerBlocked = executeTask.ContinueWith(_ => releaseCaller.Wait(TimeSpan.FromSeconds(30)), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        Assert.True(await Task.Run(() => closeRequested.Wait(TimeSpan.FromSeconds(30))));

        try
        {
            // The worker completing must get its thread back immediately. Without the fix, SetResult runs the rest of
            // ExecuteAsync and the blocking caller continuation inline and never returns.
            Task workerCompletion = Task.Run(() => closeCompletion.SetResult());
            await workerCompletion.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            releaseCaller.Set();
        }

        await executeTask.WaitAsync(TimeSpan.FromSeconds(30));
        await callerBlocked.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static (IAmqpResult, IAmqpContext) Build(string kind, Task closeTask, ManualResetEventSlim closeRequested)
    {
        var channelMock = new Mock<IChannel>();
        _ = channelMock.Setup(c => c.CloseAsync(It.IsAny<ushort>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback(() => closeRequested.Set())
            .Returns(closeTask);

        var connectionMock = new Mock<IConnection>();
        _ = connectionMock.Setup(c => c.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(channelMock.Object);

        var propertiesMock = new Mock<IReadOnlyBasicProperties>();
        _ = propertiesMock.SetupGet(it => it.MessageId).Returns("message-1");
        _ = propertiesMock.SetupGet(it => it.ReplyTo).Returns("reply-queue");

        var serializerMock = new Mock<IAmqpSerializer>();
        _ = serializerMock.Setup(it => it.Serialize(It.IsAny<BasicProperties>(), It.IsAny<object>())).Returns([1, 2, 3]);

        var request = new BasicDeliverEventArgs(
            consumerTag: "consumer-tag",
            deliveryTag: 1,
            redelivered: false,
            exchange: string.Empty,
            routingKey: "queue",
            properties: propertiesMock.Object,
            body: new ReadOnlyMemory<byte>([1, 2, 3]),
            cancellationToken: CancellationToken.None);

        var contextMock = new Mock<IAmqpContext>();
        _ = contextMock.SetupGet(it => it.Connection).Returns(connectionMock.Object);
        _ = contextMock.SetupGet(it => it.Request).Returns(request);
        _ = contextMock.SetupGet(it => it.Serializer).Returns(serializerMock.Object);
        _ = contextMock.SetupGet(it => it.QueueName).Returns("queue");
        _ = contextMock.SetupGet(it => it.CancellationToken).Returns(CancellationToken.None);

        IAmqpResult result = kind switch
        {
            "forward" => AmqpResults.Forward<object>("exchange", "routing-key", false, new object()),
            "reply" => AmqpResults.Reply<object>(new object()),
            "requeue-to-tail" => AmqpResults.RequeueToTail(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };

        return (result, contextMock.Object);
    }
}

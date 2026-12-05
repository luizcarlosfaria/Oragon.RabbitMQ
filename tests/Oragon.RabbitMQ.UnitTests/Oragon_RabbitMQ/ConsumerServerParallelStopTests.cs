using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Oragon.RabbitMQ.Consumer;
using RabbitMQ.Client;

namespace Oragon.RabbitMQ.UnitTests.Oragon_RabbitMQ;

public class ConsumerServerParallelStopTests
{
    public class TestMessage
    {
        public string Value { get; set; }
    }

    private static async Task<ConsumerServer> StartServerAsync(params Mock<IChannel>[] channels)
    {
        var connectionMock = new Mock<IConnection>();
        _ = connectionMock.Setup(it => it.CreateChannelAsync(It.IsAny<CreateChannelOptions>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Mock<IChannel>().Object);

        ServiceCollection services = new();
        services.AddRabbitMQConsumer();
        _ = services.AddSingleton(connectionMock.Object);
        _ = services.AddLogging();
        _ = services.AddNewtonsoftAmqpSerializer();
        ServiceProvider sp = services.BuildServiceProvider();

        for (int i = 0; i < channels.Length; i++)
        {
            Mock<IChannel> channel = channels[i];
            _ = channel.Setup(it => it.BasicConsumeAsync(
                    It.IsAny<string>(), false, It.IsAny<string>(), true, false,
                    It.IsAny<IDictionary<string, object>>(),
                    It.IsAny<IAsyncBasicConsumer>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync($"tag-{i}");
            _ = sp.MapQueue($"queue-{i}", (TestMessage message) => { })
                .WithChannel((_, _) => Task.FromResult(channel.Object));
        }

        ConsumerServer server = sp.GetRequiredService<ConsumerServer>();
        await server.StartAsync(CancellationToken.None);
        return server;
    }

    [Fact]
    public async Task StopAsync_ShouldStopConsumersInParallel()
    {
        // Each consumer's stop may take up to its drain budget: stopped one after the other, the budgets add up
        // and exceed the host's shutdown timeout. Both stops block until both have started: only a parallel stop
        // can complete.
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new Mock<IChannel>();
        var second = new Mock<IChannel>();
        _ = first.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => firstCanceled.TrySetResult())
            .Returns(release.Task);
        _ = second.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => secondCanceled.TrySetResult())
            .Returns(release.Task);

        ConsumerServer server = await StartServerAsync(first, second);

        Task stop = server.StopAsync(CancellationToken.None);
        try
        {
            await Task.WhenAll(firstCanceled.Task, secondCanceled.Task).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.False(stop.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
        }

        await stop.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(server.IsReadOnly);
    }

    [Fact]
    public async Task StopAsync_WhenOneConsumerFails_ShouldStopTheOthersAndRethrowTheOriginalException()
    {
        var failing = new Mock<IChannel>();
        var healthy = new Mock<IChannel>();
        _ = failing.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        _ = healthy.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // The failing consumer is the one a sequential (reverse-order) stop would hit first.
        ConsumerServer server = await StartServerAsync(healthy, failing);

        InvalidOperationException exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StopAsync(CancellationToken.None));

        Assert.Equal("boom", exception.Message);
        healthy.Verify(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StopAsync_WhenSeveralConsumersFail_ShouldThrowAggregateWithEveryFailure()
    {
        var first = new Mock<IChannel>();
        var second = new Mock<IChannel>();
        _ = first.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("first"));
        _ = second.Setup(it => it.BasicCancelAsync(It.IsAny<string>(), false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("second"));

        ConsumerServer server = await StartServerAsync(first, second);

        AggregateException exception = await Assert.ThrowsAsync<AggregateException>(() => server.StopAsync(CancellationToken.None));

        Assert.Equal(["first", "second"], exception.InnerExceptions.Select(it => it.Message).Order().ToArray());
    }

    [Fact]
    public async Task StopAsync_WhenEveryStopIsCanceled_ShouldStillResetIsReadOnly()
    {
        // Only cancellations: Task.WhenAll ends Canceled with no Exception, which skipped the reset of IsReadOnly.
        await using var server = new ConsumerServer(NullLogger<ConsumerServer>.Instance);
        using var hostCts = new CancellationTokenSource();
        await hostCts.CancelAsync();

        var consumers = (List<IHostedAmqpConsumer>)typeof(ConsumerServer)
            .GetField("internalConsumers", BindingFlags.Instance | BindingFlags.NonPublic)
            .GetValue(server);
        for (int i = 0; i < 2; i++)
        {
            var consumer = new Mock<IHostedAmqpConsumer>();
            _ = consumer.Setup(it => it.StopAsync(It.IsAny<CancellationToken>()))
                .Returns((CancellationToken cancellationToken) => Task.FromCanceled(cancellationToken));
            _ = consumer.Setup(it => it.DisposeAsync()).Returns(ValueTask.CompletedTask);
            consumers.Add(consumer.Object);
        }

        await server.StartAsync(CancellationToken.None);
        Assert.True(server.IsReadOnly);

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.StopAsync(hostCts.Token));

        Assert.False(server.IsReadOnly);
    }
}

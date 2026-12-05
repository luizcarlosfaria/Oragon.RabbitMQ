// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oragon.RabbitMQ.Consumer;
using Oragon.RabbitMQ.Consumer.Dispatch.Attributes;
using Oragon.RabbitMQ.TestsExtensions;
using RabbitMQ.Client;
using Testcontainers.RabbitMq;

namespace Oragon.RabbitMQ.IntegratedTests;

/// <summary>
/// Shutdown of MapQueue consumers against a real broker: mocks cannot show that RabbitMQ.Client 7 processes
/// channel.close-ok on the connection reader loop and awaits the consumer dispatcher workers there.
/// </summary>
public class QueueConsumerShutdownIntegratedTests : IAsyncLifetime
{
    public class ExampleMessage
    {
        public string Name { get; set; }
    }

    private static TimeSpan WaitTimeout => Debugger.IsAttached ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(15);

    private readonly RabbitMqContainer rabbitMqContainer = new RabbitMqBuilder(Constants.RabbitMQContainerImage).BuildRabbitMQ();

    public Task InitializeAsync() => this.rabbitMqContainer.StartAsync();

    public Task DisposeAsync() => this.rabbitMqContainer.DisposeAsync().AsTask();

    private async Task<IConnection> CreateConnectionAsync()
    {
        IConnection connection = null;
        var factory = new ConnectionFactory { Uri = new Uri(this.rabbitMqContainer.GetConnectionString()) };
        await SafeRunner.ExecuteWithRetry<global::RabbitMQ.Client.Exceptions.BrokerUnreachableException>(async () => connection = await factory.CreateConnectionAsync().ConfigureAwait(false)).ConfigureAwait(true);
        return connection;
    }

    private static async Task PublishAsync(IChannel channel, string queue, int count)
    {
        for (int i = 0; i < count; i++)
        {
            byte[] body = Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(new ExampleMessage { Name = $"m{i}" }));
            await channel.BasicPublishAsync(string.Empty, queue, true, body).ConfigureAwait(true);
        }
    }

    private static ServiceProvider BuildServiceProvider(IConnection sharedConnection)
    {
        ServiceCollection services = new();
        services.AddRabbitMQConsumer();
        _ = services.AddLogging();
        _ = services.AddNewtonsoftAmqpSerializer();

        // Registered as an instance: the container never disposes it, so the test keeps using it after the host.
        _ = services.AddSingleton(sharedConnection);
        return services.BuildServiceProvider();
    }

    private static async Task<uint> WaitReadyCountAsync(IChannel channel, string queue, uint expected)
    {
        var stopwatch = Stopwatch.StartNew();
        uint count;
        do
        {
            count = (await channel.QueueDeclarePassiveAsync(queue).WaitAsync(WaitTimeout).ConfigureAwait(true)).MessageCount;
            if (count == expected)
            {
                break;
            }

            await Task.Delay(50).ConfigureAwait(true);
        } while (stopwatch.Elapsed < WaitTimeout);

        return count;
    }

    [Theory(Timeout = 60000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MapQueue_WhenHandlerIsStuckAtShutdown_ShouldNotFreezeSharedConnectionAndShouldRequeueMessages(bool cooperativeHandler)
    {
        // cooperativeHandler: the handler honors its token, which the exhausted budget cancels; its cancellation must
        // not run the default failure policy (nack without requeue), which would dead-letter the message.
        string queue = $"QueueConsumerShutdown_StuckHandler_{cooperativeHandler}";
        string deadLetterQueue = queue + ".dlq";
        using IConnection connection = await this.CreateConnectionAsync().ConfigureAwait(true);
        using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        _ = await channel.QueueDeclareAsync(deadLetterQueue, durable: true, exclusive: false, autoDelete: false, arguments: null);
        _ = await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object>
        {
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = deadLetterQueue,
        });

        // One delivery gets stuck in the handler; the other two stay buffered in the client's dispatcher behind it.
        await PublishAsync(channel, queue, 3).ConfigureAwait(true);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var neverReleased = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;

        ServiceProvider sp = BuildServiceProvider(connection);
        try
        {
            _ = sp.MapQueue(queue, async Task (ExampleMessage message, CancellationToken cancellationToken) =>
                {
                    _ = Interlocked.Increment(ref handled);
                    started.TrySetResult();

                    if (cooperativeHandler)
                    {
                        await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        // Ignores every token on purpose.
                        await neverReleased.Task.ConfigureAwait(false);
                    }
                })
                .WithPrefetch(3)
                .WithDispatchConcurrency(1)
                .WithGracefulShutdown(options =>
                {
                    options.WaitForInFlightMessages = true;
                    options.DrainTimeout = TimeSpan.FromSeconds(1);
                });

            IHostedService host = sp.GetRequiredService<IHostedService>();
            await host.StartAsync(CancellationToken.None).ConfigureAwait(true);
            await started.Task.WaitAsync(WaitTimeout).ConfigureAwait(true);

            var stopwatch = Stopwatch.StartNew();
            await host.StopAsync(CancellationToken.None).WaitAsync(WaitTimeout).ConfigureAwait(true);
            await sp.DisposeAsync().AsTask().WaitAsync(WaitTimeout).ConfigureAwait(true);
            stopwatch.Stop();

            // Same connection as the stuck handler: an RPC on another channel proves the reader loop is not frozen.
            uint ready = await WaitReadyCountAsync(channel, queue, 3).ConfigureAwait(true);

            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(10), $"Stop + dispose took {stopwatch.Elapsed}.");
            Assert.Equal(3u, ready);
            Assert.Equal(0u, (await channel.QueueDeclarePassiveAsync(deadLetterQueue).WaitAsync(WaitTimeout).ConfigureAwait(true)).MessageCount);

            // The buffered deliveries were never handed to the handler after the stop.
            Assert.Equal(1, Volatile.Read(ref handled));
        }
        finally
        {
            neverReleased.TrySetResult();
            await sp.DisposeAsync().ConfigureAwait(true);
        }
    }

    [Fact(Timeout = 60000)]
    public async Task MapQueue_WithDrain_ShouldProcessEveryBufferedDeliveryBeforeStopCompletes()
    {
        const string queue = "QueueConsumerShutdown_ExactDrain";
        using IConnection connection = await this.CreateConnectionAsync().ConfigureAwait(true);
        using IChannel channel = await connection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        _ = await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: null);
        await PublishAsync(channel, queue, 5).ConfigureAwait(true);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int handled = 0;

        await using ServiceProvider sp = BuildServiceProvider(connection);
        _ = sp.MapQueue(queue, async Task (ExampleMessage message) =>
            {
                started.TrySetResult();
                await Task.Delay(100).ConfigureAwait(false);
                _ = Interlocked.Increment(ref handled);
            })
            .WithPrefetch(5)
            .WithDispatchConcurrency(1)
            .WithGracefulShutdown(options =>
            {
                options.WaitForInFlightMessages = true;
                options.DrainTimeout = TimeSpan.FromSeconds(10);
            });

        IHostedService host = sp.GetRequiredService<IHostedService>();
        await host.StartAsync(CancellationToken.None).ConfigureAwait(true);
        await started.Task.WaitAsync(WaitTimeout).ConfigureAwait(true);

        // Every message must already be in the client (unacknowledged, ready == 0): otherwise those still ready on the
        // broker when the consumer is canceled are legitimately never delivered.
        Assert.Equal(0u, await WaitReadyCountAsync(channel, queue, 0).ConfigureAwait(true));

        // Stop while deliveries are still buffered in the dispatcher behind the one in progress.
        await host.StopAsync(CancellationToken.None).WaitAsync(WaitTimeout).ConfigureAwait(true);

        Assert.Equal(5, Volatile.Read(ref handled));
        Assert.Equal(0u, await WaitReadyCountAsync(channel, queue, 0).ConfigureAwait(true));
    }

    /// <summary>Singleton used by the handler; it fails once the container disposed it.</summary>
    public sealed class TrackedDependency : IDisposable
    {
        private volatile bool disposed;

        public void Use() => ObjectDisposedException.ThrowIf(this.disposed, this);

        public void Dispose() => this.disposed = true;
    }

    [Fact(Timeout = 60000)]
    public async Task MapQueue_WhenContainerOwnsConnectionAndSingletons_ShouldSettleInFlightMessageBeforeTheyAreDisposed()
    {
        // Regression: ConsumerServer is resolved by MapQueue, BEFORE the IConnection and the handler's singletons, so
        // the container disposes them FIRST. The wait for the in-flight handlers ran in DisposeAsync, i.e. after that:
        // the handler hit a disposed singleton, the failure policy nacked without requeue and the message went to the
        // DLQ. The wait now runs in StopAsync, which the host runs before disposing the container.
        string queue = "QueueConsumerShutdown_ContainerOwnedConnection";
        string deadLetterQueue = queue + ".dlq";
        using IConnection testConnection = await this.CreateConnectionAsync().ConfigureAwait(true);
        using IChannel channel = await testConnection.CreateChannelAsync(new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true));
        _ = await channel.QueueDeclareAsync(deadLetterQueue, durable: true, exclusive: false, autoDelete: false, arguments: null);
        _ = await channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments: new Dictionary<string, object>
        {
            ["x-dead-letter-exchange"] = string.Empty,
            ["x-dead-letter-routing-key"] = deadLetterQueue,
        });
        await PublishAsync(channel, queue, 1).ConfigureAwait(true);

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int succeeded = 0;
        int failed = 0;
        var factory = new ConnectionFactory { Uri = new Uri(this.rabbitMqContainer.GetConnectionString()) };

        ServiceCollection services = new();
        services.AddRabbitMQConsumer();
        _ = services.AddLogging();
        _ = services.AddNewtonsoftAmqpSerializer();

        // Created and owned by the container (the AddRabbitMQClient pattern), disposed when the host disposes it.
        _ = services.AddSingleton(sp => factory.CreateConnectionAsync().GetAwaiter().GetResult());
        _ = services.AddSingleton<TrackedDependency>();
        ServiceProvider sp = services.BuildServiceProvider();

        _ = sp.MapQueue(queue, async Task ([FromServices] TrackedDependency dependency, ExampleMessage message) =>
        {
            started.TrySetResult();
            try
            {
                // Still running when the host starts shutting down.
                await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                dependency.Use();
                _ = Interlocked.Increment(ref succeeded);
            }
            catch (ObjectDisposedException)
            {
                _ = Interlocked.Increment(ref failed);
                throw;
            }
        });

        // What the generic host does on shutdown: stop the hosted services, then dispose the container.
        IHostedService host = sp.GetRequiredService<IHostedService>();
        await host.StartAsync(CancellationToken.None).ConfigureAwait(true);
        await started.Task.WaitAsync(WaitTimeout).ConfigureAwait(true);
        await host.StopAsync(CancellationToken.None).WaitAsync(WaitTimeout).ConfigureAwait(true);
        await sp.DisposeAsync().AsTask().WaitAsync(WaitTimeout).ConfigureAwait(true);

        // The in-flight message was settled successfully (or, at worst, returned to the queue); never dead-lettered.
        uint deadLettered = (await channel.QueueDeclarePassiveAsync(deadLetterQueue).WaitAsync(WaitTimeout).ConfigureAwait(true)).MessageCount;
        uint ready = (await channel.QueueDeclarePassiveAsync(queue).WaitAsync(WaitTimeout).ConfigureAwait(true)).MessageCount;

        Assert.Equal(0u, deadLettered);
        Assert.Equal(0, Volatile.Read(ref failed));
        Assert.True(Volatile.Read(ref succeeded) == 1 ? ready == 0 : ready == 1, $"succeeded={succeeded}, ready={ready}");
    }
}

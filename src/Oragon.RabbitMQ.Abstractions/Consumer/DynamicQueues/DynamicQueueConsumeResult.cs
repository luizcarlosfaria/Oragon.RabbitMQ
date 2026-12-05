// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

namespace Oragon.RabbitMQ.Consumer.DynamicQueues;

/// <summary>
/// Dynamic queue consumption result.
/// </summary>
public sealed record DynamicQueueConsumeResult
{
    /// <summary>
    /// Gets the final status.
    /// </summary>
    public required DynamicQueueConsumeStatus Status { get; init; }

    /// <summary>
    /// Gets the queue name.
    /// </summary>
    public required string QueueName { get; init; }

    /// <summary>
    /// Gets the initial ready message count.
    /// </summary>
    public long? InitialReadyCount { get; init; }

    /// <summary>
    /// Gets the remaining ready message count.
    /// </summary>
    /// <remarks>
    /// After a consumption cycle, the count is taken AFTER the consumption channel is closed, on a new short-lived
    /// channel, so deliveries that were left unacknowledged (and returned by the close) are included.
    /// <see langword="null"/> means the count could not be obtained; <c>0</c> is also reported when the queue no
    /// longer exists.
    /// </remarks>
    public long? RemainingReadyCount { get; init; }

    /// <summary>
    /// Gets the number of received messages.
    /// </summary>
    public int MessagesReceived { get; init; }

    /// <summary>
    /// Gets the number of acked messages.
    /// </summary>
    public int MessagesAcked { get; init; }

    /// <summary>
    /// Gets the number of nacked messages.
    /// </summary>
    public int MessagesNacked { get; init; }

    /// <summary>
    /// Gets the number of rejected messages.
    /// </summary>
    public int MessagesRejected { get; init; }

    /// <summary>
    /// Gets elapsed time.
    /// </summary>
    public TimeSpan Elapsed { get; init; }

    /// <summary>
    /// Gets a value indicating whether the broker canceled the consumer (for example, the queue was deleted or a
    /// policy/leader change canceled it). A cancellation issued by the consumer itself never sets this flag.
    /// </summary>
    public bool BrokerCanceledConsumer { get; init; }

    /// <summary>
    /// Gets a value indicating whether the shutdown budget was exhausted before the in-flight messages finished.
    /// The channel is closed anyway, so those messages are returned to the queue and redelivered.
    /// </summary>
    public bool InFlightDrainTimedOut { get; init; }

    /// <summary>
    /// Gets a value indicating whether the queue may still have work for another cycle.
    /// </summary>
    /// <remarks>
    /// The rule, evaluated in order:
    /// <list type="number">
    /// <item><description><see langword="true"/> when <see cref="InFlightDrainTimedOut"/> is <see langword="true"/> (messages were returned to the queue).</description></item>
    /// <item><description><see langword="false"/> when <see cref="Status"/> is <see cref="DynamicQueueConsumeStatus.Skipped"/> (the start hook chose not to own the queue) or <see cref="DynamicQueueConsumeStatus.QueueMissing"/>.</description></item>
    /// <item><description><see langword="true"/> when <see cref="Status"/> is <see cref="DynamicQueueConsumeStatus.Deferred"/> or <see cref="DynamicQueueConsumeStatus.Interrupted"/> (caller cancellation, broker cancellation or abnormal channel shutdown).</description></item>
    /// <item><description>Otherwise, <see langword="true"/> when <see cref="RemainingReadyCount"/> is <see langword="null"/> (unknown) or greater than zero.</description></item>
    /// </list>
    /// The rule errs on the side of <see langword="true"/>: an unnecessary extra cycle is cheap (it ends as
    /// <see cref="DynamicQueueConsumeStatus.Empty"/> or by idle timeout), while a false <see langword="false"/>
    /// leaves backlog idle until new traffic arrives.
    /// </remarks>
    public bool HasPendingWork
    {
        get
        {
            if (this.InFlightDrainTimedOut)
            {
                return true;
            }

            return this.Status switch
            {
                DynamicQueueConsumeStatus.Skipped or DynamicQueueConsumeStatus.QueueMissing => false,
                DynamicQueueConsumeStatus.Deferred or DynamicQueueConsumeStatus.Interrupted => true,
                _ => this.RemainingReadyCount is not { } remaining || remaining > 0,
            };
        }
    }

    /// <summary>
    /// Gets the failure exception.
    /// </summary>
    public Exception Exception { get; init; }
}

// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using RabbitMQ.Client;

namespace Oragon.RabbitMQ.Consumer;

/// <summary>
/// Channel close that never waits past a deadline, shared by the MapQueue and the dynamic consumers.
/// </summary>
/// <remarks>
/// <para>
/// RabbitMQ.Client 7 ignores the caller's token for most of <c>CloseAsync</c> on an open channel: the RPC lock and the
/// close-ok are bounded only by the client's ContinuationTimeout (20 seconds by default), and only the final wait for
/// the consumer dispatcher honors the token. The synchronous <c>Dispose</c> of a channel that is still open runs an
/// abort with <see cref="CancellationToken.None"/>. Neither can therefore be used as a time limit.
/// </para>
/// <para>
/// Here the close is awaited with <see cref="Task.WaitAsync(CancellationToken)"/> on the deadline. When the deadline
/// wins, the close is ABANDONED: it keeps running in the background and the channel is disposed asynchronously when it
/// ends. The broker returns unacknowledged deliveries to the queue when it processes the close (or when the connection
/// goes away), so abandoning the wait never loses a message.
/// </para>
/// </remarks>
internal static class BoundedChannelClose
{
    private const ushort AmqpReplySuccess = 200;

    // CancellationTokenSource.CancelAfter/Task.WaitAsync reject delays above ~49 days; ~24.8 days is used as the cap.
    internal static readonly TimeSpan MaxTimerDelay = TimeSpan.FromMilliseconds(int.MaxValue);

    private static readonly TimeSpan s_minimumCloseReserve = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Clamps a timer delay to <see cref="MaxTimerDelay"/>.
    /// </summary>
    internal static TimeSpan ClampTimerDelay(TimeSpan delay) => delay <= MaxTimerDelay ? delay : MaxTimerDelay;

    /// <summary>
    /// Share of a shutdown budget reserved for the channel close: 20% of the budget, but at least 1 second, and never
    /// more than half of the budget (so very small budgets still leave time for the messages in progress).
    /// </summary>
    internal static TimeSpan GetCloseReserve(TimeSpan budget)
    {
        TimeSpan half = budget / 2;
        TimeSpan floor = half < s_minimumCloseReserve ? half : s_minimumCloseReserve;
        TimeSpan fraction = budget / 5;
        return fraction > floor ? fraction : floor;
    }

    /// <summary>
    /// Closes the channel (reply code 200) and disposes it, never waiting past <paramref name="deadline"/>.
    /// </summary>
    /// <returns>
    /// <see langword="null"/> when the channel was already closed or closed cleanly in time; a
    /// <see cref="TimeoutException"/> when the close was abandoned at the deadline; otherwise the close failure.
    /// </returns>
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Channel close is best-effort: a failed close still leaves the channel unusable and the broker requeues unacknowledged deliveries.")]
    internal static async Task<Exception> CloseAndDisposeAsync(IChannel channel, CancellationToken deadline)
    {
        ArgumentNullException.ThrowIfNull(channel);

        if (!channel.IsOpen)
        {
            // Nothing to close: Dispose does not abort a closed channel.
            channel.Dispose();
            return null;
        }

        Task close = null;
        Exception failure = null;
        try
        {
            close = channel.CloseAsync(AmqpReplySuccess, "Goodbye", false, deadline);
            await close.WaitAsync(deadline).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            failure = new TimeoutException("The channel close did not complete before the deadline and was abandoned in the background.");
        }
        catch (Exception exception)
        {
            failure = exception;
        }
        finally
        {
            // CloseAsync completes when the channel's dispatcher worker task completes, and that completion runs its
            // continuations INLINE, in registration order, on the worker's thread. The connection reader loop
            // (processing this very channel.close-ok) awaits the same worker task, possibly after us. Continuing
            // inline would run everything downstream of this await (the rest of the shutdown, the caller's
            // continuation) ahead of the reader loop on that thread; any synchronous wait there deadlocks the
            // connection. ConfigureAwait(ForceYielding) on the pending task would NOT prevent this: it only yields on
            // an already-completed task. Hence the explicit yield, also when the close throws or times out.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }

        if (close is { IsCompleted: true } && !channel.IsOpen)
        {
            // The close attempt is over and the channel is closed: Dispose does not run an abort.
            channel.Dispose();
        }
        else
        {
            // Close still pending, or the channel is still open (the close failed before setting its close reason):
            // a synchronous Dispose would run an unbounded abort here.
            _ = DisposeWhenCloseEndsAsync(channel, close);
        }

        return failure;
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Background disposal of an abandoned channel: there is nobody left to report to.")]
    private static async Task DisposeWhenCloseEndsAsync(IChannel channel, Task close)
    {
        if (close != null)
        {
            try
            {
                await close.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed: the close failure was already reported (or abandoned) by the caller.
            }
        }

        // Never run the disposal inline on a client worker thread (see the yield in CloseAndDisposeAsync).
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        try
        {
            // Asynchronous: if the channel is still open this aborts it without blocking a thread.
            await channel.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Best-effort.
        }
    }
}

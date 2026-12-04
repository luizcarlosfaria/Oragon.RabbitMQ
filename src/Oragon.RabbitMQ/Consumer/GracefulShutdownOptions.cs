// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

namespace Oragon.RabbitMQ.Consumer;

/// <summary>
/// Options for graceful consumer shutdown.
/// </summary>
public sealed class GracefulShutdownOptions
{
    /// <summary>
    /// Gets or sets a value indicating whether the context cancellation token is canceled on stop.
    /// </summary>
    /// <remarks>
    /// Only the HANDLER's token is canceled: the settlement keeps a token bounded by <see cref="DrainTimeout"/>, so a
    /// handler that finishes anyway still acks. A handler that throws the cancellation leaves its message unsettled
    /// (it returns to the queue). When enabled, no delivery is admitted after the stop, even with
    /// <see cref="WaitForInFlightMessages"/>.
    /// </remarks>
    public bool CancelContextTokenOnStop { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether every delivery already dispatched to the client, including those still
    /// buffered behind the one in progress, is processed before the stop completes (exact drain).
    /// </summary>
    /// <remarks>
    /// The handlers already running are ALWAYS awaited by the stop (bounded by <see cref="DrainTimeout"/> and by the
    /// host shutdown timeout). Without this option the buffered deliveries are not processed and return to the queue.
    /// </remarks>
    public bool WaitForInFlightMessages { get; set; }

    /// <summary>
    /// Gets or sets the maximum time to wait for in-flight messages (the consumer's shutdown budget).
    /// </summary>
    /// <remarks>
    /// Armed once, at the stop (or at the dispose of a consumer that was not stopped). It bounds the consumer
    /// cancellation, the wait for the handlers and their settlement; when it expires the handlers still running are
    /// abandoned and their messages return to the queue. The channel close that follows is bounded separately, by 20%
    /// of this value (at least 1 second, at most half of it). Values above ~24.8 days are clamped. Without graceful
    /// options the consumer uses a 30-second budget.
    /// </remarks>
    public TimeSpan DrainTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

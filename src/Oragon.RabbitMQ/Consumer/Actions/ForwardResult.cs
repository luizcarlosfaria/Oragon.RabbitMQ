// Licensed to LuizCarlosFaria, gaGO.io, Mensageria .NET, Cloud Native .NET and ACADEMIA.DEV under one or more agreements.
// The ACADEMIA.DEV licenses this file to you under the MIT license.

using RabbitMQ.Client;

namespace Oragon.RabbitMQ.Consumer.Actions;

/// <summary>
/// Represents the result of forwarding objects to a RabbitMQ exchange with a specified routing key.
/// </summary>
/// <remarks>This class encapsulates the details required to forward messages to a RabbitMQ exchange, including
/// the exchange name, routing key,  mandatory flag, and the objects to be forwarded. It is designed to be used in
/// AMQP-based messaging scenarios.
/// BasicProperties.[DeliveryModeType|MessageId|CorrelationId] will be overrided after action BasicPropertiesConfigureAction execution.
/// </remarks>
/// <typeparam name="T">The type of objects being forwarded.</typeparam>
public class ForwardResult<T> : IAmqpResult
{

    private readonly T[] objectsToForward;


    /// <summary>
    /// Initializes a new instance of the <see cref="ForwardResult{T}"/> class, representing the result of forwarding
    /// objects to a specified exchange and routing key.
    /// </summary>
    /// <param name="exchange">The name of the exchange to which the objects will be forwarded. Cannot be <see langword="null"/>.</param>
    /// <param name="routingKey">The routing key used to route the forwarded objects. Cannot be <see langword="null"/>.</param>
    /// <param name="mandatory">A value indicating whether the forwarding operation is mandatory. If <see langword="true"/>, the operation
    /// requires confirmation that the message was routed successfully.</param>
    /// <param name="basicPropertiesConfigureAction">Action for configure BasicProperties. Use to set properties like Expiration, Priority, ReplyTo etc</param>
    /// <param name="objectsToForward">The objects to be forwarded. Cannot be <see langword="null"/> and must contain at least one object.</param>

    internal ForwardResult(string exchange, string routingKey, bool mandatory, Action<T, IBasicProperties> basicPropertiesConfigureAction = null, params T[] objectsToForward)
    {
        ArgumentNullException.ThrowIfNull(exchange, nameof(exchange));
        ArgumentNullException.ThrowIfNull(routingKey, nameof(routingKey));
        ArgumentNullException.ThrowIfNull(objectsToForward, nameof(objectsToForward));

        this.Exchange = exchange;
        this.RoutingKey = routingKey;
        this.Mandatory = mandatory;
        this.BasicPropertiesConfigureAction = basicPropertiesConfigureAction;
        this.objectsToForward = objectsToForward;
    }

    /// <summary>
    /// Gets the name of the name of exchange on RabbitMQ that will receive this messages.
    /// </summary>
    public string Exchange { get; }

    /// <summary>
    /// Gets the routing key used to delivery the message.
    /// </summary>
    public string RoutingKey { get; }

    /// <summary>
    /// Gets a value indicating whether the associated item is mandatory.
    /// </summary>
    public bool Mandatory { get; }

    /// <summary>
    /// Action for configure BasicProperties. Use to set properties like Expiration, Priority, ReplyTo etc. that are not set by default in the ForwardResult class. The action
    /// is invoked for each object being forwarded, allowing customization of the message properties before publishing.
    /// </summary>
    public Action<T, IBasicProperties> BasicPropertiesConfigureAction { get; }


    /// <summary>
    /// Executes the forwarding operation for the specified AMQP context.
    /// </summary>
    /// <remarks>This method processes the provided <paramref name="context"/> and forwards objects, if any,
    /// to the reply queue specified in the context's request properties. Each forwarded object is  serialized and
    /// published as a message with a unique message ID and correlation ID.</remarks>
    /// <param name="context">The AMQP context containing the request and channel information.  This parameter cannot be <see
    /// langword="null"/>.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    public async Task ExecuteAsync(IAmqpContext context)
    {
        ArgumentNullException.ThrowIfNull(context, nameof(context));

        if (this.objectsToForward != null && this.objectsToForward.Length != 0)
        {
            // Create a dedicated channel for forwarding to avoid race conditions
            // when the consumer channel is used concurrently
            using IChannel forwardChannel = await context.Connection.CreateChannelAsync(
                new CreateChannelOptions(
                    publisherConfirmationsEnabled: true,
                    publisherConfirmationTrackingEnabled: true),
                context.CancellationToken).ConfigureAwait(true);

            try
            {
                foreach (T objectToForward in this.objectsToForward)
                {
                    await this.ForwardMessage(context, forwardChannel, objectToForward).ConfigureAwait(true);
                }
            }
            finally
            {
                try
                {
                    await forwardChannel.CloseAsync(cancellationToken: CancellationToken.None).ConfigureAwait(true);
                }
                finally
                {
                    // CloseAsync completes when this channel's dispatcher worker task completes, which runs its continuations
                    // INLINE on the worker's thread, possibly ahead of the connection reader loop (which awaits the same task
                    // while processing channel.close-ok). Continuing inline hands that thread to the rest of the consumer
                    // pipeline and the next handler; a synchronous wait there that needs the reader loop deadlocks the
                    // connection. ForceYielding only yields on an already-completed task (on a pending task the async builder
                    // still runs the continuation inline), hence the explicit yield instead of ConfigureAwait on CloseAsync.
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding | ConfigureAwaitOptions.ContinueOnCapturedContext);
                }
            }
        }
    }

    private async Task ForwardMessage(IAmqpContext context, IChannel channel, T objectToForward)
    {
        var forwardBasicProperties = new BasicProperties
        {
            //ReplyTo = this.ReplyTo,
            //Priority = this.Priority,
            //Expiration = this.Expiration,
        };

        this.BasicPropertiesConfigureAction?.Invoke(objectToForward, forwardBasicProperties);

        forwardBasicProperties.DeliveryMode = DeliveryModes.Persistent;
        forwardBasicProperties.MessageId = Guid.NewGuid().ToString("D");
        forwardBasicProperties.CorrelationId = context.Request.BasicProperties.MessageId ?? context.Request.BasicProperties.CorrelationId;

        // With publisher confirmation tracking enabled, mandatory: true makes the client
        // surface an unroutable message as a PublishException — the caller's choice.
        await channel.BasicPublishAsync(
            exchange: this.Exchange,
            routingKey: this.RoutingKey,
            mandatory: this.Mandatory,
            basicProperties: forwardBasicProperties,
            body: context.Serializer.Serialize(forwardBasicProperties, objectToForward),
            cancellationToken: context.CancellationToken).ConfigureAwait(true);
    }
}

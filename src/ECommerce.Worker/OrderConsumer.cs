using System.Text.Json;
using ECommerce.Core.Events;
using ECommerce.Infrastructure.Orders;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace ECommerce.Worker;

/// <summary>
/// Acknowledges a message only after its order is saved. If the worker dies before that,
/// RabbitMQ gives the message to the next worker.
/// </summary>
public sealed class OrderConsumer(
    IServiceScopeFactory scopes, IOptions<RabbitMqOptions> options, ILogger<OrderConsumer> logger)
    : RabbitMqService(options, logger)
{
    protected override async Task RunAsync(IChannel channel, CancellationToken ct)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += (_, args) =>
        {
            closed.TrySetException(new InvalidOperationException($"The channel closed: {args.ReplyText}"));
            return Task.CompletedTask;
        };

        // One message at a time. RabbitMQ counts every message a stopped worker held, so waiting ones must not be among them.
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: 1, global: false, ct);
        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += (_, delivery) => HandleAsync(channel, delivery, ct);

        // RabbitMQ can cancel the consumer and leave the channel open, for example when the queue is deleted.
        consumer.UnregisteredAsync += (_, _) =>
        {
            closed.TrySetException(new InvalidOperationException("RabbitMQ cancelled the consumer"));
            return Task.CompletedTask;
        };
        await channel.BasicConsumeAsync(OrderQueues.Main, autoAck: false, consumer, ct);

        await closed.Task.WaitAsync(ct);
    }

    private async Task HandleAsync(IChannel channel, BasicDeliverEventArgs delivery, CancellationToken ct)
    {
        using var logScope = logger.BeginScope("CorrelationId:{CorrelationId}", delivery.BasicProperties.CorrelationId);

        try
        {
            if (Parse(delivery) is not { } message)
            {
                await MoveToDeadQueueAsync(channel, delivery, "The message is not a valid order event", ct);
                return;
            }

            await ProcessAsync(channel, delivery, message.OrderId, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Not acknowledged, so RabbitMQ delivers it again.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not handle message {MessageId}, trying again later", delivery.BasicProperties.MessageId);
            await channel.BasicRejectAsync(delivery.DeliveryTag, requeue: false, ct);
        }
    }

    private async Task ProcessAsync(IChannel channel, BasicDeliverEventArgs delivery, Guid orderId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<OrderProcessor>();

        if (OrderQueues.InterruptedAttempts(delivery.BasicProperties) >= Options.MaxAttempts)
        {
            await GiveUpAsync(processor, channel, delivery, orderId, "The worker stopped every time it tried this order", ct);
            return;
        }

        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeLimit.CancelAfter(Options.ProcessingTimeout);

        try
        {
            var result = await processor.ProcessAsync(orderId, timeLimit.Token);
            if (result == ProcessResult.NotFound)
            {
                await MoveToDeadQueueAsync(channel, delivery, $"Order {orderId} does not exist", ct);
                return;
            }

            logger.LogInformation("Order {OrderId}: {Result}", orderId, result);
            await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && OrderQueues.FailedAttempts(delivery.BasicProperties) + 1 >= Options.MaxAttempts)
        {
            logger.LogError(ex, "Order {OrderId} failed {Attempts} times", orderId, Options.MaxAttempts);
            await GiveUpAsync(processor, channel, delivery, orderId, ex.Message, ct);
        }
    }

    private async Task GiveUpAsync(
        OrderProcessor processor, IChannel channel, BasicDeliverEventArgs delivery, Guid orderId, string reason, CancellationToken ct)
    {
        await processor.FailAsync(orderId, $"Failed after {Options.MaxAttempts} attempts", ct);
        await MoveToDeadQueueAsync(channel, delivery, reason, ct);
    }

    private async Task MoveToDeadQueueAsync(IChannel channel, BasicDeliverEventArgs delivery, string reason, CancellationToken ct)
    {
        logger.LogWarning("Moving message {MessageId} to {Queue}: {Reason}",
            delivery.BasicProperties.MessageId, OrderQueues.Dead, reason);
        var properties = new BasicProperties
        {
            Persistent = true,
            MessageId = delivery.BasicProperties.MessageId,
            CorrelationId = delivery.BasicProperties.CorrelationId,
            ContentType = "application/json",
            Headers = new Dictionary<string, object?> { ["reason"] = reason }
        };
        await channel.BasicPublishAsync("", OrderQueues.Dead, mandatory: true, properties, delivery.Body, ct);
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false, ct);
    }

    private static OrderPlaced? Parse(BasicDeliverEventArgs delivery)
    {
        try
        {
            return JsonSerializer.Deserialize<OrderPlaced>(delivery.Body.Span) is { } message && message.OrderId != Guid.Empty
                ? message
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

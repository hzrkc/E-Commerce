using System.Text;
using ECommerce.Core.Events;
using RabbitMQ.Client;

namespace ECommerce.Worker;

/// <summary>
/// A rejected message goes from the main queue to the retry queue, waits there, and returns to the main queue.
/// Messages that keep failing end up in the dead queue, where a person can look at them.
/// </summary>
public static class OrderQueues
{
    public const string Main = OrderPlaced.Queue;
    public const string Retry = Main + ".retry";
    public const string Dead = Main + ".dead";

    public static async Task DeclareAsync(IChannel channel, TimeSpan retryDelay, CancellationToken ct)
    {
        await DeclareAsync(channel, Main, DeadLetterTo(Retry), ct);
        await DeclareAsync(channel, Retry, new(DeadLetterTo(Main)) { ["x-message-ttl"] = (long)retryDelay.TotalMilliseconds }, ct);
        await DeclareAsync(channel, Dead, [], ct);
    }

    /// <summary>
    /// How often a worker stopped while it held this message. RabbitMQ keeps the count, and at 20 it would move the
    /// message to the retry queue for good, so the worker has to give up earlier.
    /// </summary>
    public static long InterruptedAttempts(IReadOnlyBasicProperties properties) =>
        properties.Headers?.TryGetValue("x-delivery-count", out var count) == true ? Convert.ToInt64(count) : 0;

    /// <summary>How often this message already left the main queue unprocessed. RabbitMQ keeps the count.</summary>
    public static long FailedAttempts(IReadOnlyBasicProperties properties)
    {
        if (properties.Headers?.TryGetValue("x-death", out var value) != true || value is not IList<object?> deaths)
        {
            return 0;
        }

        return deaths
            .OfType<IDictionary<string, object?>>()
            .Where(death => death.TryGetValue("queue", out var queue) && queue is byte[] name && Encoding.UTF8.GetString(name) == Main)
            .Sum(death => Convert.ToInt64(death["count"]));
    }

    private static Task DeclareAsync(IChannel channel, string queue, Dictionary<string, object?> arguments, CancellationToken ct)
    {
        arguments["x-queue-type"] = "quorum";
        return channel.QueueDeclareAsync(queue, durable: true, exclusive: false, autoDelete: false, arguments, cancellationToken: ct);
    }

    // "at-least-once" makes RabbitMQ keep a message until the next queue has confirmed it. It needs "reject-publish".
    private static Dictionary<string, object?> DeadLetterTo(string queue) => new()
    {
        ["x-dead-letter-exchange"] = "",
        ["x-dead-letter-routing-key"] = queue,
        ["x-dead-letter-strategy"] = "at-least-once",
        ["x-overflow"] = "reject-publish"
    };
}

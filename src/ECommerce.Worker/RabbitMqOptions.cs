using System.ComponentModel.DataAnnotations;

namespace ECommerce.Worker;

public sealed class RabbitMqOptions
{
    [Required]
    public Uri Uri { get; init; } = null!;

    /// <summary>How often an order is tried before it is marked Failed.</summary>
    [Range(1, 20)]
    public int MaxAttempts { get; init; }

    /// <summary>A slower attempt counts as failed. Keep it well below RabbitMQ's own limit, which is 30 minutes.</summary>
    [Range(typeof(TimeSpan), "00:00:00.1", "00:10:00")]
    public TimeSpan ProcessingTimeout { get; init; }

    /// <summary>Part of the retry queue's definition: delete that queue after changing it.</summary>
    public TimeSpan RetryDelay { get; init; }
}

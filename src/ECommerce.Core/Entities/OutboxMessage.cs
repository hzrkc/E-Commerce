namespace ECommerce.Core.Entities;

/// <summary>A message saved in the same transaction as the change it announces.</summary>
public class OutboxMessage
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Queue { get; set; }
    public required string Payload { get; set; }
    public string? CorrelationId { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }
}

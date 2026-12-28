using System.Text;
using ECommerce.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;

namespace ECommerce.Worker;

/// <summary>
/// Sends saved messages to RabbitMQ. A crash between sending and marking sends a message twice, never zero times,
/// and <see cref="Infrastructure.Orders.OrderProcessor"/> ignores the second one.
/// </summary>
public sealed class OutboxPublisher(
    IServiceScopeFactory scopes, IOptions<RabbitMqOptions> options, ILogger<OutboxPublisher> logger)
    : RabbitMqService(options, logger)
{
    private const int BatchSize = 100;
    private static readonly TimeSpan IdleDelay = TimeSpan.FromMilliseconds(500);

    protected override async Task RunAsync(IChannel channel, CancellationToken ct)
    {
        while (true)
        {
            if (await PublishBatchAsync(channel, ct) < BatchSize)
            {
                await Task.Delay(IdleDelay, ct);
            }
        }
    }

    private async Task<int> PublishBatchAsync(IChannel channel, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // SKIP LOCKED lets several workers publish side by side without taking the same rows.
        var messages = await db.OutboxMessages.FromSql(
            $"""
            SELECT * FROM "OutboxMessages" WHERE "SentAt" IS NULL
            ORDER BY "CreatedAt" LIMIT {BatchSize} FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

        foreach (var message in messages)
        {
            var properties = new BasicProperties
            {
                Persistent = true,
                MessageId = message.Id.ToString(),
                CorrelationId = message.CorrelationId,
                ContentType = "application/json"
            };
            await channel.BasicPublishAsync(
                "", message.Queue, mandatory: true, properties, Encoding.UTF8.GetBytes(message.Payload), ct);
            message.SentAt = DateTime.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return messages.Count;
    }
}

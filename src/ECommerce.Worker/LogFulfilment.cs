using ECommerce.Core;
using ECommerce.Core.Entities;

namespace ECommerce.Worker;

/// <summary>Stands in for a payment or shipping provider.</summary>
public sealed class LogFulfilment(ILogger<LogFulfilment> logger) : IOrderFulfilment
{
    public Task FulfilAsync(Order order, CancellationToken ct)
    {
        logger.LogInformation("Fulfilled order {OrderId}", order.Id);
        return Task.CompletedTask;
    }
}

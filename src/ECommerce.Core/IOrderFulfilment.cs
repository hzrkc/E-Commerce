using ECommerce.Core.Entities;

namespace ECommerce.Core;

/// <summary>
/// The outside work an order needs, such as charging a card or booking a courier.
/// It can run more than once for the same order, so use the order id as the idempotency key.
/// When every attempt fails, the order is marked Failed even if an attempt did reach the provider,
/// so a real implementation also needs a way to refund or cancel.
/// </summary>
public interface IOrderFulfilment
{
    Task FulfilAsync(Order order, CancellationToken ct);
}

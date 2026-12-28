using System.Text.Json;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;
using ECommerce.Core.Events;
using ECommerce.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ECommerce.Infrastructure.Orders;

public enum PlaceOrderError { ProductNotFound, OutOfStock, UserNotFound }

public sealed class OrderService(ApplicationDbContext db, OrderListCache cache)
{
    public const int ListLimit = 50;

    public async Task<(Order? Order, PlaceOrderError? Error)> PlaceAsync(
        Guid userId, Guid productId, int quantity, PaymentMethod paymentMethod, string? correlationId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        // Check and take the stock in one statement, so two orders can never take the same unit.
        // The row stays locked until the commit, so the price read below belongs to this order.
        var available = db.Products.Where(p => p.Id == productId && p.IsActive);
        var taken = await available
            .Where(p => p.StockQuantity >= quantity)
            .ExecuteUpdateAsync(set => set
                .SetProperty(p => p.StockQuantity, p => p.StockQuantity - quantity)
                .SetProperty(p => p.UpdatedAt, DateTime.UtcNow), ct);

        if (taken == 0)
        {
            return (null, await available.AnyAsync(ct) ? PlaceOrderError.OutOfStock : PlaceOrderError.ProductNotFound);
        }

        var price = await available.Select(p => p.Price).SingleAsync(ct);
        var order = new Order
        {
            UserId = userId,
            ProductId = productId,
            Quantity = quantity,
            PaymentMethod = paymentMethod,
            TotalAmount = price * quantity
        };

        db.Orders.Add(order);
        db.OutboxMessages.Add(new OutboxMessage
        {
            Queue = OrderPlaced.Queue,
            Payload = JsonSerializer.Serialize(new OrderPlaced(order.Id)),
            CorrelationId = correlationId
        });

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            // The product row is locked, so only the user can be missing: a token outlives its deleted user.
            return (null, PlaceOrderError.UserNotFound);
        }

        await transaction.CommitAsync(ct);
        await cache.InvalidateAsync(userId);

        return (order, null);
    }

    /// <summary>The user's newest orders.</summary>
    public Task<IReadOnlyList<Order>> ListAsync(Guid userId, CancellationToken ct) =>
        cache.GetOrLoadAsync(userId, () => db.Orders.AsNoTracking()
            .Where(o => o.UserId == userId)
            .OrderByDescending(o => o.CreatedAt)
            .Take(ListLimit)
            .ToListAsync(ct), ct);

    public Task<Order?> FindAsync(Guid userId, Guid orderId, CancellationToken ct) =>
        db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId && o.UserId == userId, ct);
}

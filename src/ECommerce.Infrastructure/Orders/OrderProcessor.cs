using ECommerce.Core;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;
using ECommerce.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Infrastructure.Orders;

public enum ProcessResult { Processed, AlreadyDone, NotFound }

/// <summary>Moves an order out of Pending exactly once, however often its message arrives.</summary>
public sealed class OrderProcessor(ApplicationDbContext db, IOrderFulfilment fulfilment, OrderListCache cache)
{
    public async Task<ProcessResult> ProcessAsync(Guid orderId, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var order = await LockAsync(orderId, ct);
        if (order is null)
        {
            return ProcessResult.NotFound;
        }

        if (order.Status != OrderStatus.Pending)
        {
            return ProcessResult.AlreadyDone;
        }

        // WaitAsync keeps the time limit even when an implementation ignores its token.
        await fulfilment.FulfilAsync(order, ct).WaitAsync(ct);

        order.Status = OrderStatus.Processed;
        order.ProcessedAt = order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await cache.InvalidateAsync(order.UserId);

        return ProcessResult.Processed;
    }

    /// <summary>Gives up on an order and puts its stock back.</summary>
    public async Task FailAsync(Guid orderId, string reason, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var order = await LockAsync(orderId, ct);
        if (order is not { Status: OrderStatus.Pending })
        {
            return;
        }

        order.Status = OrderStatus.Failed;
        order.ProcessingNotes = reason;
        order.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        await db.Products
            .Where(p => p.Id == order.ProductId)
            .ExecuteUpdateAsync(set => set.SetProperty(p => p.StockQuantity, p => p.StockQuantity + order.Quantity), ct);
        await transaction.CommitAsync(ct);
        await cache.InvalidateAsync(order.UserId);
    }

    // A second worker holding the same message waits here, then sees that the order is no longer Pending.
    private Task<Order?> LockAsync(Guid orderId, CancellationToken ct) =>
        db.Orders.FromSql($"""SELECT * FROM "Orders" WHERE "Id" = {orderId} FOR UPDATE""").SingleOrDefaultAsync(ct);
}

using System.Text.Json;
using ECommerce.Core.Enums;
using ECommerce.Core.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace ECommerce.Tests;

public sealed class MigrationTests(TestApp app)
{
    [Fact]
    public async Task Orders_from_the_first_version_are_kept_and_pending_ones_get_a_message()
    {
        await using var db = app.CreateDatabaseContext("upgrade_test");
        await db.GetService<IMigrator>().MigrateAsync("InitialCreate");
        var (userId, productId, orderId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Users" ("Id", "Username", "Email", "PasswordHash", "IsActive", "CreatedAt")
            VALUES ({userId}, 'old', 'old@example.test', '', true, now());
            INSERT INTO "Products" ("Id", "Name", "Description", "Price", "StockQuantity", "IsActive", "CreatedAt")
            VALUES ({productId}, 'Old product', '', 10, 1, true, now());
            INSERT INTO "Orders" ("Id", "UserId", "ProductId", "Quantity", "PaymentMethod", "Status", "TotalAmount", "CreatedAt")
            VALUES ({orderId}, {userId.ToString()}, {productId.ToString()}, 1, 'CreditCard', 'Pending', 10, now());
            """);

        await db.Database.MigrateAsync();

        var order = await db.Orders.SingleAsync();
        Assert.Equal((orderId, userId, productId, OrderStatus.Pending), (order.Id, order.UserId, order.ProductId, order.Status));
        var message = await db.OutboxMessages.SingleAsync();
        Assert.Equal(new OrderPlaced(orderId), JsonSerializer.Deserialize<OrderPlaced>(message.Payload));
        Assert.Equal(OrderPlaced.Queue, message.Queue);
    }
}

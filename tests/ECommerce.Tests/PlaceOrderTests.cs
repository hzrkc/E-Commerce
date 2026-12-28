using System.Net;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;
using ECommerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace ECommerce.Tests;

public sealed class PlaceOrderTests(TestApp app) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await app.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_last_unit_is_sold_once_when_twenty_orders_arrive_together()
    {
        var productId = await app.AddProductAsync(stock: 1);
        var client = await app.SignInAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => TestApp.PostOrderAsync(client, productId)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.Equal(19, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(0, await app.GetStockAsync(productId));
        Assert.Equal(1, await app.InDatabaseAsync(db => db.Orders.CountAsync()));
    }

    [Fact]
    public async Task The_database_refuses_a_negative_stock()
    {
        await app.AddProductAsync(stock: 1);

        var error = await Assert.ThrowsAsync<PostgresException>(() => app.InDatabaseAsync(db =>
            db.Products.ExecuteUpdateAsync(set => set.SetProperty(p => p.StockQuantity, p => p.StockQuantity - 2))));

        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
    }

    [Fact]
    public async Task Order_stock_and_message_are_saved_together()
    {
        var productId = await app.AddProductAsync(stock: 5, price: 12.50m);
        var client = await app.SignInAsync();

        var order = await TestApp.PlaceOrderAsync(client, productId, quantity: 2);

        Assert.Equal(25.00m, order.TotalAmount);
        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Equal(3, await app.GetStockAsync(productId));
        var message = await app.InDatabaseAsync(db => db.OutboxMessages.SingleAsync());
        Assert.Contains(order.Id.ToString(), message.Payload);
        Assert.Null(message.SentAt);
    }

    [Fact]
    public async Task Nothing_is_saved_when_the_message_cannot_be_saved()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var client = await app.SignInAsync();
        var userId = (await app.GetOrderAsync((await TestApp.PlaceOrderAsync(client, productId)).Id)).UserId;

        // The correlation id is longer than its column, so PostgreSQL refuses the outbox row.
        await using var scope = app.Api.Services.CreateAsyncScope();
        await Assert.ThrowsAsync<DbUpdateException>(() => scope.ServiceProvider.GetRequiredService<OrderService>()
            .PlaceAsync(userId, productId, 1, PaymentMethod.CreditCard, new string('x', 200), CancellationToken.None));

        Assert.Equal(4, await app.GetStockAsync(productId));
        Assert.Equal(1, await app.InDatabaseAsync(db => db.Orders.CountAsync()));
    }

    [Fact]
    public async Task An_unknown_product_and_a_bad_quantity_are_refused()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var client = await app.SignInAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await TestApp.PostOrderAsync(client, Guid.NewGuid())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await TestApp.PostOrderAsync(client, productId, quantity: 0)).StatusCode);
        Assert.Equal(5, await app.GetStockAsync(productId));
    }

    [Fact]
    public async Task Orders_work_while_Redis_is_down()
    {
        await using var api = app.CreateApi(redis: "localhost:1");
        var productId = await app.AddProductAsync(stock: 5);
        var client = await app.SignInAsync(api);

        var order = await TestApp.PlaceOrderAsync(client, productId);

        Assert.Equal(order.Id, Assert.Single(await TestApp.ListOrdersAsync(client)).Id);
    }

    [Fact]
    public async Task Orders_work_when_Redis_stops_answering()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var client = await app.SignInAsync();
        await TestApp.PlaceOrderAsync(client, productId);
        Assert.Single(await TestApp.ListOrdersAsync(client));

        await app.WithoutRedisAsync(async () =>
        {
            await TestApp.PlaceOrderAsync(client, productId);
            Assert.Equal(2, (await TestApp.ListOrdersAsync(client)).Count);
        });
    }

    [Fact]
    public async Task A_slow_reader_does_not_bring_an_old_list_back()
    {
        var cache = app.Api.Services.GetRequiredService<OrderListCache>();
        var userId = Guid.NewGuid();
        var newOrder = new Order { UserId = userId };

        await cache.GetOrLoadAsync(userId, async () =>
        {
            // The list was read as empty, and an order is saved before that empty list reaches the cache.
            await cache.InvalidateAsync(userId);
            return [];
        }, CancellationToken.None);

        var orders = await cache.GetOrLoadAsync(userId, () => Task.FromResult(new List<Order> { newOrder }), CancellationToken.None);
        Assert.Equal(newOrder.Id, Assert.Single(orders).Id);
    }

    [Fact]
    public async Task A_token_of_a_deleted_user_is_refused()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var client = await app.SignInAsync();
        await app.InDatabaseAsync(db => db.Users.ExecuteDeleteAsync());

        Assert.Equal(HttpStatusCode.Unauthorized, (await TestApp.PostOrderAsync(client, productId)).StatusCode);
        Assert.Equal(5, await app.GetStockAsync(productId));
    }
}

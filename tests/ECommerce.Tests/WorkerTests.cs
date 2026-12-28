using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using ECommerce.Core;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;
using ECommerce.Core.Events;
using ECommerce.Worker;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;

namespace ECommerce.Tests;

public sealed class WorkerTests(TestApp app) : IAsyncLifetime
{
    public async ValueTask InitializeAsync() => await app.ResetAsync();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task An_order_placed_while_the_worker_is_down_is_processed_later()
    {
        var client = await app.SignInAsync();
        var order = await TestApp.PlaceOrderAsync(client, await app.AddProductAsync(stock: 5));
        Assert.Equal(OrderStatus.Pending, Assert.Single(await TestApp.ListOrdersAsync(client)).Status);

        using var worker = await app.StartWorkerAsync(new FakeFulfilment());

        // The list was cached as Pending above, so this also shows that the worker clears the cache.
        await TestApp.EventuallyAsync(
            async () => Assert.Single(await TestApp.ListOrdersAsync(client)).Status == OrderStatus.Processed,
            "the user sees the order as Processed");
        Assert.NotNull((await app.GetOrderAsync(order.Id)).ProcessedAt);
        await worker.StopAsync();
    }

    [Fact]
    public async Task A_failed_order_is_tried_again()
    {
        var order = await PlaceOrderAsync();
        var fulfilment = new FakeFulfilment((attempt, _) =>
            attempt < TestApp.MaxAttempts ? throw new InvalidOperationException("Provider is down") : Task.CompletedTask);

        using var worker = await app.StartWorkerAsync(fulfilment);

        await WaitForStatusAsync(order.Id, OrderStatus.Processed);
        Assert.Equal(TestApp.MaxAttempts, fulfilment.Attempts.Count);
        await worker.StopAsync();
    }

    [Fact]
    public async Task An_order_that_keeps_failing_gives_its_stock_back_and_keeps_its_message()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var order = await TestApp.PlaceOrderAsync(await app.SignInAsync(), productId, quantity: 2);
        Assert.Equal(3, await app.GetStockAsync(productId));
        var fulfilment = new FakeFulfilment((_, _) => throw new InvalidOperationException("Card refused"));

        using var worker = await app.StartWorkerAsync(fulfilment);

        await WaitForStatusAsync(order.Id, OrderStatus.Failed);
        Assert.Equal(5, await app.GetStockAsync(productId));
        Assert.Equal(TestApp.MaxAttempts, fulfilment.Attempts.Count);
        Assert.Contains(order.Id.ToString(), await ReadDeadMessageAsync());
        await worker.StopAsync();
    }

    [Fact]
    public async Task An_order_survives_a_worker_that_stops_halfway()
    {
        var order = await PlaceOrderAsync();
        var stuck = new FakeFulfilment((_, ct) => Task.Delay(Timeout.Infinite, ct));
        using (var first = await app.StartWorkerAsync(stuck))
        {
            await TestApp.EventuallyAsync(() => Task.FromResult(!stuck.Attempts.IsEmpty), "the first worker takes the order");
            await first.StopAsync();
        }

        Assert.Equal(OrderStatus.Pending, (await app.GetOrderAsync(order.Id)).Status);
        using var second = await app.StartWorkerAsync(new FakeFulfilment());

        await WaitForStatusAsync(order.Id, OrderStatus.Processed);
        await second.StopAsync();
    }

    [Fact]
    public async Task A_provider_that_never_answers_does_not_block_the_worker()
    {
        var order = await PlaceOrderAsync();
        var fulfilment = new FakeFulfilment((attempt, _) =>
            attempt == 1 ? new TaskCompletionSource().Task : Task.CompletedTask);

        using var worker = await app.StartWorkerAsync(fulfilment);

        await WaitForStatusAsync(order.Id, OrderStatus.Processed);
        Assert.Equal(2, fulfilment.Attempts.Count);
        await worker.StopAsync();
    }

    [Fact]
    public async Task The_worker_recovers_when_its_queue_is_deleted()
    {
        using var worker = await app.StartWorkerAsync(new FakeFulfilment());
        var first = await PlaceOrderAsync();
        await WaitForStatusAsync(first.Id, OrderStatus.Processed);

        await app.InRabbitMqAsync(channel => channel.QueueDeleteAsync(OrderQueues.Main));
        var second = await PlaceOrderAsync();

        await WaitForStatusAsync(second.Id, OrderStatus.Processed);
        await worker.StopAsync();
    }

    [Fact]
    public async Task Two_workers_with_the_same_message_process_the_order_once()
    {
        var order = await PlaceOrderAsync();
        await DeclareQueuesAsync();
        await PublishAsync(JsonSerializer.Serialize(new OrderPlaced(order.Id)));
        await PublishAsync(JsonSerializer.Serialize(new OrderPlaced(order.Id)));
        var fulfilment = new FakeFulfilment((_, ct) => Task.Delay(700, ct));

        using var first = await app.StartWorkerAsync(fulfilment);
        using var second = await app.StartWorkerAsync(fulfilment);

        await WaitForStatusAsync(order.Id, OrderStatus.Processed);
        Assert.Single(fulfilment.Attempts);
        await Task.WhenAll(first.StopAsync(), second.StopAsync());
    }

    [Fact]
    public async Task An_order_that_stops_the_worker_every_time_is_given_up()
    {
        var productId = await app.AddProductAsync(stock: 5);
        var order = await TestApp.PlaceOrderAsync(await app.SignInAsync(), productId);
        await DeclareQueuesAsync();
        await PublishAsync(JsonSerializer.Serialize(new OrderPlaced(order.Id)));

        // Taking the message and closing the channel without an answer is what a crash looks like to RabbitMQ.
        for (var crash = 0; crash < TestApp.MaxAttempts; crash++)
        {
            await TestApp.EventuallyAsync(
                async () => await app.InRabbitMqAsync(channel => channel.BasicGetAsync(OrderQueues.Main, autoAck: false)) is not null,
                "the message is delivered again");
        }

        var fulfilment = new FakeFulfilment();
        using var worker = await app.StartWorkerAsync(fulfilment);

        await WaitForStatusAsync(order.Id, OrderStatus.Failed);
        Assert.Empty(fulfilment.Attempts);
        Assert.Equal(5, await app.GetStockAsync(productId));
        Assert.Contains(order.Id.ToString(), await ReadDeadMessageAsync());
        await worker.StopAsync();
    }

    [Fact]
    public async Task A_message_that_arrives_twice_is_processed_once()
    {
        var fulfilment = new FakeFulfilment();
        using var worker = await app.StartWorkerAsync(fulfilment);
        var first = await PlaceOrderAsync();
        await WaitForStatusAsync(first.Id, OrderStatus.Processed);

        await PublishAsync(JsonSerializer.Serialize(new OrderPlaced(first.Id)));
        var second = await PlaceOrderAsync();
        await WaitForStatusAsync(second.Id, OrderStatus.Processed);

        // Messages are handled in order, so the repeated one is finished by now.
        Assert.Equal([first.Id, second.Id], fulfilment.Attempts);
        await worker.StopAsync();
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"OrderId":"0199b0a0-0000-7000-8000-000000000000"}""")]
    public async Task A_message_without_a_real_order_goes_to_the_dead_queue(string body)
    {
        await DeclareQueuesAsync();
        await PublishAsync(body);

        using var worker = await app.StartWorkerAsync(new FakeFulfilment());

        Assert.Equal(body, await ReadDeadMessageAsync());
        await worker.StopAsync();
    }

    private async Task<Api.OrderResponse> PlaceOrderAsync() =>
        await TestApp.PlaceOrderAsync(await app.SignInAsync(), await app.AddProductAsync(stock: 5));

    private Task WaitForStatusAsync(Guid orderId, OrderStatus status) =>
        TestApp.EventuallyAsync(async () => (await app.GetOrderAsync(orderId)).Status == status, $"the order becomes {status}");

    private Task DeclareQueuesAsync() =>
        app.InRabbitMqAsync(async channel =>
        {
            await OrderQueues.DeclareAsync(channel, TestApp.RetryDelay, CancellationToken.None);
            return true;
        });

    private Task PublishAsync(string body) =>
        app.InRabbitMqAsync(async channel =>
        {
            await channel.BasicPublishAsync("", OrderQueues.Main, Encoding.UTF8.GetBytes(body));
            return true;
        });

    private async Task<string> ReadDeadMessageAsync()
    {
        string? body = null;
        await TestApp.EventuallyAsync(async () =>
        {
            var message = await app.InRabbitMqAsync(channel => channel.BasicGetAsync(OrderQueues.Dead, autoAck: true));
            body = message is null ? null : Encoding.UTF8.GetString(message.Body.Span);
            return body is not null;
        }, "a message reaches the dead queue");
        return body!;
    }

    private sealed class FakeFulfilment(Func<int, CancellationToken, Task>? onAttempt = null) : IOrderFulfilment
    {
        public ConcurrentQueue<Guid> Attempts { get; } = new();

        public Task FulfilAsync(Order order, CancellationToken ct)
        {
            Attempts.Enqueue(order.Id);
            return onAttempt?.Invoke(Attempts.Count, ct) ?? Task.CompletedTask;
        }
    }
}

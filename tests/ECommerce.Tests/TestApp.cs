using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using ECommerce.Api;
using ECommerce.Core;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;
using ECommerce.Infrastructure.Data;
using ECommerce.Tests;
using ECommerce.Worker;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using RabbitMQ.Client;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;
using Xunit.Sdk;
using Xunit.v3;

[assembly: AssemblyFixture(typeof(TestApp))]
[assembly: Parallelization(Mode = ParallelMode.None)]

namespace ECommerce.Tests;

/// <summary>The real API and worker on real PostgreSQL, RabbitMQ and Redis containers.</summary>
public sealed class TestApp : IAsyncLifetime
{
    public const int MaxAttempts = 3;
    public static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4-management-alpine").Build();
    private readonly RedisContainer _redis = new RedisBuilder("redis:7-alpine").Build();

    public WebApplicationFactory<Program> Api { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync(), _redis.StartAsync());
        Api = CreateApi(_redis.GetConnectionString());
        await InDatabaseAsync(db => db.Database.MigrateAsync());
    }

    public async ValueTask DisposeAsync()
    {
        await Api.DisposeAsync();
        await _postgres.DisposeAsync();
        await _rabbitMq.DisposeAsync();
        await _redis.DisposeAsync();
    }

    public WebApplicationFactory<Program> CreateApi(string redis) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder
            .UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString())
            .UseSetting("ConnectionStrings:Redis", redis)
            .UseSetting("Jwt:SecretKey", Guid.NewGuid().ToString("N")));

    /// <summary>Opens another database on the same server. It is created by its first migration.</summary>
    public ApplicationDbContext CreateDatabaseContext(string database) =>
        new(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString()) { Database = database }.ConnectionString)
            .Options);

    /// <summary>Removes all orders and messages, so a test only sees its own.</summary>
    public async Task ResetAsync()
    {
        await InDatabaseAsync(db => db.Database.ExecuteSqlAsync(
            $"""TRUNCATE "Orders", "OutboxMessages", "Products", "Users" """));
        await InRabbitMqAsync(async channel =>
        {
            foreach (var queue in new[] { OrderQueues.Main, OrderQueues.Retry, OrderQueues.Dead })
            {
                await channel.QueueDeleteAsync(queue);
            }

            return true;
        });
    }

    public async Task<IHost> StartWorkerAsync(IOrderFulfilment fulfilment)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Postgres"] = _postgres.GetConnectionString(),
            ["ConnectionStrings:Redis"] = _redis.GetConnectionString(),
            ["RabbitMq:Uri"] = _rabbitMq.GetConnectionString(),
            ["RabbitMq:MaxAttempts"] = MaxAttempts.ToString(),
            ["RabbitMq:RetryDelay"] = RetryDelay.ToString(),
            ["RabbitMq:ProcessingTimeout"] = "00:00:01"
        });
        builder.AddOrderWorker();
        builder.Services.AddSingleton(fulfilment);

        var worker = builder.Build();
        await worker.StartAsync();
        return worker;
    }

    /// <summary>Freezes Redis while the action runs.</summary>
    public async Task WithoutRedisAsync(Func<Task> action)
    {
        await _redis.PauseAsync();
        try
        {
            await action();
        }
        finally
        {
            await _redis.UnpauseAsync();
        }
    }

    public async Task<Guid> AddProductAsync(int stock, decimal price = 10)
    {
        var product = new Product { Name = "Test product", Price = price, StockQuantity = stock };
        await InDatabaseAsync(async db =>
        {
            db.Products.Add(product);
            return await db.SaveChangesAsync();
        });
        return product.Id;
    }

    /// <summary>Registers a new user and returns a client that is signed in as that user.</summary>
    public async Task<HttpClient> SignInAsync(WebApplicationFactory<Program>? api = null)
    {
        var client = (api ?? Api).CreateClient();
        var name = $"user-{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString();
        (await client.PostAsJsonAsync("api/auth/register", new RegisterRequest(name, $"{name}@example.test", password))).EnsureSuccessStatusCode();
        var response = await client.PostAsJsonAsync("api/auth/login", new LoginRequest(name, password));
        var login = await ReadAsync<LoginResponse>(response);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", login.Token);
        return client;
    }

    public static Task<HttpResponseMessage> PostOrderAsync(HttpClient client, Guid productId, int quantity = 1) =>
        client.PostAsJsonAsync("api/orders", new CreateOrderRequest(productId, quantity, PaymentMethod.CreditCard));

    public static async Task<OrderResponse> PlaceOrderAsync(HttpClient client, Guid productId, int quantity = 1) =>
        await ReadAsync<OrderResponse>(await PostOrderAsync(client, productId, quantity));

    public static async Task<List<OrderResponse>> ListOrdersAsync(HttpClient client) =>
        await ReadAsync<List<OrderResponse>>(await client.GetAsync("api/orders"));

    public Task<Order> GetOrderAsync(Guid id) => InDatabaseAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == id));

    public Task<int> GetStockAsync(Guid productId) =>
        InDatabaseAsync(db => db.Products.Where(p => p.Id == productId).Select(p => p.StockQuantity).SingleAsync());

    public Task InDatabaseAsync(Func<ApplicationDbContext, Task> action) =>
        InDatabaseAsync(async db =>
        {
            await action(db);
            return true;
        });

    public async Task<T> InDatabaseAsync<T>(Func<ApplicationDbContext, Task<T>> action)
    {
        await using var scope = Api.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    public async Task<T> InRabbitMqAsync<T>(Func<IChannel, Task<T>> action)
    {
        var factory = new ConnectionFactory { Uri = new Uri(_rabbitMq.GetConnectionString()) };
        await using var connection = await factory.CreateConnectionAsync();
        await using var channel = await connection.CreateChannelAsync();
        return await action(channel);
    }

    /// <summary>Waits until the condition is true, and fails the test after 20 seconds.</summary>
    public static async Task EventuallyAsync(Func<Task<bool>> condition, string expectation)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Did not happen in time: {expectation}");
            await Task.Delay(50);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<T>(Json))!;
    }
}

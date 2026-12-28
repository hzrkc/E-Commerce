using ECommerce.Infrastructure.Data;
using ECommerce.Infrastructure.Orders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

namespace ECommerce.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(configuration.GetRequiredConnectionString("Postgres")));

        services.AddStackExchangeRedisCache(options =>
        {
            var redis = ConfigurationOptions.Parse(configuration.GetRequiredConnectionString("Redis"));
            redis.AbortOnConnectFail = false;
            redis.ConnectTimeout = redis.AsyncTimeout = redis.SyncTimeout = 500;
            redis.BacklogPolicy = BacklogPolicy.FailFast;
            options.ConfigurationOptions = redis;
            options.InstanceName = "ecommerce:";
        });

        services.AddSingleton<OrderListCache>();
        services.AddScoped<OrderService>();
        return services;
    }

    private static string GetRequiredConnectionString(this IConfiguration configuration, string name) =>
        configuration.GetConnectionString(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Connection string '{name}' is missing. Set ConnectionStrings__{name}.");
}

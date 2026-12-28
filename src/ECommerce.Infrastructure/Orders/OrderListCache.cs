using System.Text.Json;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Order = ECommerce.Core.Entities.Order;

namespace ECommerce.Infrastructure.Orders;

/// <summary>
/// Caches each user's order list. Every change gives the user a new version, and the version is part of the key.
/// A slow reader that still holds the old list saves it under the old version, where nobody looks again.
/// Redis is optional: when it is down, requests go to PostgreSQL. A change made during that time can leave
/// an old list visible until its lifetime ends.
/// </summary>
public sealed class OrderListCache(IDistributedCache cache, ILogger<OrderListCache> logger)
{
    private static readonly DistributedCacheEntryOptions ListLifetime = new()
    {
        AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30)
    };

    // Longer than the list's, so an old list is always gone before its version is forgotten.
    private static readonly DistributedCacheEntryOptions VersionLifetime = new()
    {
        AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10)
    };

    public async Task<IReadOnlyList<Order>> GetOrLoadAsync(
        Guid userId, Func<Task<List<Order>>> load, CancellationToken ct)
    {
        string? key = null;
        byte[]? cached = null;
        await TryAsync(async () =>
        {
            var version = await cache.GetStringAsync(VersionKey(userId), ct);
            key = $"orders:{userId}:{version}";
            cached = await cache.GetAsync(key, ct);
        });

        if (cached is not null)
        {
            return JsonSerializer.Deserialize<List<Order>>(cached)!;
        }

        var orders = await load();
        if (key is not null)
        {
            await TryAsync(() => cache.SetAsync(key, JsonSerializer.SerializeToUtf8Bytes(orders), ListLifetime, ct));
        }

        return orders;
    }

    // No cancellation token: the change is already committed, so the old list has to go.
    public Task InvalidateAsync(Guid userId) =>
        TryAsync(() => cache.SetStringAsync(VersionKey(userId), Guid.NewGuid().ToString("N"), VersionLifetime));

    private static string VersionKey(Guid userId) => $"orders-version:{userId}";

    private async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is RedisException or RedisTimeoutException)
        {
            logger.LogWarning(ex, "Order list cache is unavailable, using the database");
        }
    }
}

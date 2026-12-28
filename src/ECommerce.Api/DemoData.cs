using ECommerce.Core.Entities;
using ECommerce.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Api;

public static class DemoData
{
    /// <summary>Creates the tables and two products, so the sample can be tried right after it starts.</summary>
    public static async Task PrepareAsync(IServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.MigrateAsync();

        if (!await db.Products.AnyAsync())
        {
            db.Products.AddRange(
                new Product { Name = "Keyboard", Price = 89.90m, StockQuantity = 25 },
                new Product { Name = "Monitor", Price = 249.00m, StockQuantity = 1 });
            await db.SaveChangesAsync();
        }
    }
}

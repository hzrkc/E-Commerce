using ECommerce.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace ECommerce.Api.Controllers;

[ApiController]
[Route("api/products")]
public sealed class ProductsController(ApplicationDbContext db) : ControllerBase
{
    [HttpGet]
    public Task<List<ProductResponse>> List(CancellationToken ct) =>
        db.Products
            .Where(p => p.IsActive)
            .OrderBy(p => p.Name)
            .Take(100)
            .Select(p => new ProductResponse(p.Id, p.Name, p.Description, p.Price, p.StockQuantity))
            .ToListAsync(ct);
}

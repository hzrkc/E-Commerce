using System.Diagnostics;
using ECommerce.Infrastructure.Orders;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.JsonWebTokens;

namespace ECommerce.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/orders")]
public sealed class OrdersController(OrderService orders) : ControllerBase
{
    // The owner always comes from the token, never from the request.
    private Guid UserId => Guid.Parse(User.FindFirst(JwtRegisteredClaimNames.Sub)!.Value);

    [HttpPost]
    public async Task<ActionResult<OrderResponse>> Create(CreateOrderRequest request, CancellationToken ct)
    {
        var (order, error) = await orders.PlaceAsync(
            UserId, request.ProductId, request.Quantity, request.PaymentMethod, Activity.Current?.TraceId.ToString(), ct);

        return error switch
        {
            PlaceOrderError.ProductNotFound => Problem("The product does not exist.", statusCode: StatusCodes.Status404NotFound),
            PlaceOrderError.OutOfStock => Problem("There is not enough stock.", statusCode: StatusCodes.Status409Conflict),
            PlaceOrderError.UserNotFound => Unauthorized(),
            _ => CreatedAtAction(nameof(Get), new { id = order!.Id }, OrderResponse.From(order))
        };
    }

    [HttpGet]
    public async Task<IEnumerable<OrderResponse>> List(CancellationToken ct) =>
        (await orders.ListAsync(UserId, ct)).Select(OrderResponse.From);

    // Another user's order gives the same 404 as an order that does not exist.
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<OrderResponse>> Get(Guid id, CancellationToken ct) =>
        await orders.FindAsync(UserId, id, ct) is { } order ? OrderResponse.From(order) : NotFound();
}

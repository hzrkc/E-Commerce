using System.ComponentModel.DataAnnotations;
using ECommerce.Core.Entities;
using ECommerce.Core.Enums;

namespace ECommerce.Api;

public sealed record RegisterRequest(
    [Required, StringLength(100, MinimumLength = 3), RegularExpression(Text.Visible)] string Username,
    [Required, EmailAddress, StringLength(200), RegularExpression(Text.Visible)] string Email,
    [Required, StringLength(72, MinimumLength = 8)] string Password);

public sealed record LoginRequest(
    [Required, RegularExpression(Text.Visible)] string Username,
    [Required] string Password);

public static class Text
{
    /// <summary>No control characters. PostgreSQL cannot store a zero character at all.</summary>
    public const string Visible = @"\P{C}+";
}

public sealed record LoginResponse(string Token, DateTime ExpiresAt);

public sealed record CreateOrderRequest(
    Guid ProductId,
    [Range(1, 1000)] int Quantity,
    [EnumDataType(typeof(PaymentMethod))] PaymentMethod PaymentMethod);

public sealed record OrderResponse(
    Guid Id, Guid ProductId, int Quantity, PaymentMethod PaymentMethod, OrderStatus Status,
    decimal TotalAmount, DateTime CreatedAt, DateTime? ProcessedAt)
{
    public static OrderResponse From(Order order) => new(
        order.Id, order.ProductId, order.Quantity, order.PaymentMethod, order.Status,
        order.TotalAmount, order.CreatedAt, order.ProcessedAt);
}

public sealed record ProductResponse(Guid Id, string Name, string Description, decimal Price, int StockQuantity);

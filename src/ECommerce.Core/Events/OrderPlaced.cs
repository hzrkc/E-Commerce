namespace ECommerce.Core.Events;

public sealed record OrderPlaced(Guid OrderId)
{
    public const string Queue = "orders.placed";
}

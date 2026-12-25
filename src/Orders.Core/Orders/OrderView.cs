namespace Orders.Core.Orders;

/// <summary>An order as stored and as returned by GET /orders/{id}.</summary>
public sealed record OrderView(
    string OrderId,
    string CustomerId,
    OrderStatus Status,
    IReadOnlyList<OrderLine> Lines,
    int TotalPence,
    string? PaymentId,
    string? DeclineReason,
    int Attempts,
    DateTimeOffset PlacedAt,
    DateTimeOffset UpdatedAt);

public sealed record OrderLine(string Sku, int Quantity, int UnitPricePence)
{
    public int LineTotalPence => Quantity * UnitPricePence;
}

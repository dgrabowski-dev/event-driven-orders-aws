namespace Orders.Core.Orders;

/// <summary>What a client posts to create an order. Note there are no prices: they come from <see cref="Catalog"/>.</summary>
public sealed record PlaceOrderRequest(string? CustomerId, IReadOnlyList<PlaceOrderLine>? Lines);

public sealed record PlaceOrderLine(string? Sku, int Quantity);

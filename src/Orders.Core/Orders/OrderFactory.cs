using Orders.Core.Messaging;

namespace Orders.Core.Orders;

/// <summary>Validates a client request and turns it into the message the processor consumes.</summary>
public static class OrderFactory
{
    public const int MaxLines = 20;
    public const int MaxQuantity = 50;
    public const int MaxIdempotencyKeyLength = 100;

    public static OrderFactoryResult Create(PlaceOrderRequest request, string? idempotencyKey, TimeProvider clock)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > MaxIdempotencyKeyLength)
        {
            errors["Idempotency-Key"] = [$"The Idempotency-Key header is required, up to {MaxIdempotencyKeyLength} characters."];
        }

        if (string.IsNullOrWhiteSpace(request.CustomerId) || request.CustomerId.Length > 64)
        {
            errors["customerId"] = ["customerId is required, up to 64 characters."];
        }

        var lines = new List<OrderLine>();
        if (request.Lines is not { Count: > 0 and <= MaxLines })
        {
            errors["lines"] = [$"An order needs between 1 and {MaxLines} lines."];
        }
        else
        {
            for (var i = 0; i < request.Lines.Count; i++)
            {
                var line = request.Lines[i];
                if (line.Sku is null || !Catalog.TryFind(line.Sku, out var product))
                {
                    errors[$"lines[{i}].sku"] = [$"Unknown product '{line.Sku}'."];
                    continue;
                }

                if (line.Quantity is < 1 or > MaxQuantity)
                {
                    errors[$"lines[{i}].quantity"] = [$"Quantity must be between 1 and {MaxQuantity}."];
                    continue;
                }

                if (lines.Any(l => l.Sku == product.Sku))
                {
                    errors[$"lines[{i}].sku"] = [$"'{product.Sku}' appears more than once. Combine the quantities."];
                    continue;
                }

                lines.Add(new OrderLine(product.Sku, line.Quantity, product.UnitPricePence));
            }
        }

        if (errors.Count > 0)
        {
            return new OrderFactoryResult(null, errors);
        }

        var message = new OrderPlacedMessage(
            OrderPlacedMessage.CurrentSchemaVersion,
            OrderId.From(request.CustomerId!, idempotencyKey!),
            request.CustomerId!,
            lines,
            lines.Sum(l => l.LineTotalPence),
            clock.GetUtcNow());

        return new OrderFactoryResult(message, errors);
    }
}

public sealed record OrderFactoryResult(OrderPlacedMessage? Message, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool Succeeded => Message is not null;
}

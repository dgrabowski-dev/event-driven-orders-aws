using System.Globalization;
using Amazon.DynamoDBv2.Model;
using Orders.Core.Orders;

namespace Orders.Infrastructure.DynamoDb;

/// <summary>
/// Maps orders to and from DynamoDB items. Kept explicit rather than using the object persistence model,
/// so the stored shape is visible and stable.
/// </summary>
internal static class OrderItem
{
    public const string PartitionKey = "pk";

    public static string Key(string orderId) => "ORDER#" + orderId;

    public static Dictionary<string, AttributeValue> KeyOf(string orderId) => new() { [PartitionKey] = S(Key(orderId)) };

    public static AttributeValue S(string value) => new() { S = value };

    public static AttributeValue N(long value) => new() { N = value.ToString(CultureInfo.InvariantCulture) };

    public static AttributeValue Time(DateTimeOffset value) => S(value.ToString("O", CultureInfo.InvariantCulture));

    public static AttributeValue Lines(IEnumerable<OrderLine> lines) => new()
    {
        L = lines.Select(line => new AttributeValue
        {
            M = new Dictionary<string, AttributeValue>
            {
                ["Sku"] = S(line.Sku),
                ["Quantity"] = N(line.Quantity),
                ["UnitPricePence"] = N(line.UnitPricePence),
            },
        }).ToList(),
    };

    public static OrderView ToView(Dictionary<string, AttributeValue> item) => new(
        OrderId: item[PartitionKey].S["ORDER#".Length..],
        CustomerId: item["CustomerId"].S,
        Status: Enum.Parse<OrderStatus>(item["Status"].S),
        Lines: (item["Lines"].L ?? []).Select(l => new OrderLine(
            l.M["Sku"].S,
            int.Parse(l.M["Quantity"].N, CultureInfo.InvariantCulture),
            int.Parse(l.M["UnitPricePence"].N, CultureInfo.InvariantCulture))).ToList(),
        TotalPence: int.Parse(item["TotalPence"].N, CultureInfo.InvariantCulture),
        PaymentId: OptionalString(item, "PaymentId"),
        DeclineReason: OptionalString(item, "DeclineReason"),
        Attempts: int.Parse(item["Attempts"].N, CultureInfo.InvariantCulture),
        PlacedAt: DateTimeOffset.Parse(item["PlacedAt"].S, CultureInfo.InvariantCulture),
        UpdatedAt: DateTimeOffset.Parse(item["UpdatedAt"].S, CultureInfo.InvariantCulture));

    private static string? OptionalString(Dictionary<string, AttributeValue> item, string name) =>
        item.TryGetValue(name, out var value) ? value.S : null;
}

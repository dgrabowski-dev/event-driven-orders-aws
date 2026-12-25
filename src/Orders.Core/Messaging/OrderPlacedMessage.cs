using System.Security.Cryptography;
using System.Text;

namespace Orders.Core.Messaging;

/// <summary>
/// The SQS message contract between the API and the processor. Adding optional fields is safe;
/// anything else needs a new <see cref="SchemaVersion"/> that the processor understands first.
/// </summary>
public sealed record OrderPlacedMessage(
    int SchemaVersion,
    string OrderId,
    string CustomerId,
    IReadOnlyList<Orders.OrderLine> Lines,
    int TotalPence,
    DateTimeOffset PlacedAt)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>
    /// Fingerprint of what was ordered. Two messages with the same order id but different hashes mean the
    /// client reused an Idempotency-Key for a different order.
    /// </summary>
    public string PayloadHash()
    {
        var canonical = new StringBuilder(CustomerId);
        foreach (var line in Lines.OrderBy(l => l.Sku, StringComparer.Ordinal))
        {
            canonical.Append('\n').Append(line.Sku).Append('|').Append(line.Quantity).Append('|').Append(line.UnitPricePence);
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));
    }
}

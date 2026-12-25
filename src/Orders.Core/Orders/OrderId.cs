using System.Security.Cryptography;
using System.Text;

namespace Orders.Core.Orders;

/// <summary>
/// Order ids are derived from the customer and the client's Idempotency-Key, so a client that retries a
/// request gets the same order id, and the processor collapses the duplicate.
/// </summary>
public static class OrderId
{
    public static string From(string customerId, string idempotencyKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{customerId}\n{idempotencyKey}"));
        return "ord_" + Convert.ToHexStringLower(hash.AsSpan(0, 12));
    }

    public static bool IsValid(string value) =>
        value.Length == 28 && value.StartsWith("ord_", StringComparison.Ordinal) && value[4..].All(char.IsAsciiHexDigitLower);
}

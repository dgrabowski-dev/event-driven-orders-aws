using Orders.Core.Orders;

namespace Orders.Core.Processing;

public abstract record ClaimResult
{
    /// <summary>This processor holds the lease. <paramref name="Attempt"/> is its fencing token.</summary>
    public sealed record Claimed(int Attempt) : ClaimResult;

    /// <summary>The order already reached a final status. The message is a duplicate.</summary>
    public sealed record AlreadyCompleted(OrderView Order) : ClaimResult;

    /// <summary>Another processor holds an unexpired lease. Try again later.</summary>
    public sealed record HeldByAnother(DateTimeOffset LeaseExpiresAt) : ClaimResult;

    /// <summary>The order id exists with different contents: an Idempotency-Key was reused for a different order.</summary>
    public sealed record PayloadMismatch(OrderView Existing) : ClaimResult;
}

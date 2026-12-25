using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Payments;

namespace Orders.Core.Processing;

public interface IOrderRepository
{
    /// <summary>
    /// Atomically takes the processing lease for an order. Succeeds if the order is new, or if a previous
    /// attempt with the same payload let its lease expire (it crashed or timed out).
    /// </summary>
    Task<ClaimResult> TryClaimAsync(OrderPlacedMessage message, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken);

    /// <summary>
    /// Records the final status. Only succeeds if <paramref name="attempt"/> still holds the lease, so a slow
    /// processor whose lease expired cannot overwrite the work of the one that took over (a fencing token).
    /// </summary>
    Task<bool> TryCompleteAsync(string orderId, int attempt, OrderStatus status, PaymentResult payment, DateTimeOffset now, CancellationToken cancellationToken);

    Task<OrderView?> GetAsync(string orderId, CancellationToken cancellationToken);
}

using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Payments;
using Orders.Core.Processing;

namespace Orders.Tests;

/// <summary>
/// Same conditional rules as DynamoOrderRepository. The integration tests run the same scenarios against
/// DynamoDB Local, which is what keeps this fake honest.
/// </summary>
internal sealed class InMemoryOrderRepository : IOrderRepository
{
    private readonly Dictionary<string, Stored> orders = [];

    public Task<ClaimResult> TryClaimAsync(OrderPlacedMessage message, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        var hash = message.PayloadHash();
        if (!orders.TryGetValue(message.OrderId, out var stored))
        {
            orders[message.OrderId] = new Stored(View(message, OrderStatus.Processing, attempts: 1, now), hash, leaseExpiresAt);
            return Task.FromResult<ClaimResult>(new ClaimResult.Claimed(1));
        }

        if (stored.PayloadHash != hash)
        {
            return Task.FromResult<ClaimResult>(new ClaimResult.PayloadMismatch(stored.View));
        }

        if (stored.View.Status != OrderStatus.Processing)
        {
            return Task.FromResult<ClaimResult>(new ClaimResult.AlreadyCompleted(stored.View));
        }

        if (stored.LeaseExpiresAt >= now)
        {
            return Task.FromResult<ClaimResult>(new ClaimResult.HeldByAnother(stored.LeaseExpiresAt!.Value));
        }

        var attempt = stored.View.Attempts + 1;
        orders[message.OrderId] = stored with { View = stored.View with { Attempts = attempt, UpdatedAt = now }, LeaseExpiresAt = leaseExpiresAt };
        return Task.FromResult<ClaimResult>(new ClaimResult.Claimed(attempt));
    }

    public Task<bool> TryCompleteAsync(string orderId, int attempt, OrderStatus status, PaymentResult payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var stored = orders[orderId];
        if (stored.View.Status != OrderStatus.Processing || stored.View.Attempts != attempt)
        {
            return Task.FromResult(false);
        }

        orders[orderId] = stored with
        {
            View = stored.View with { Status = status, PaymentId = payment.PaymentId, DeclineReason = payment.DeclineReason, UpdatedAt = now },
            LeaseExpiresAt = null,
        };
        return Task.FromResult(true);
    }

    public Task<OrderView?> GetAsync(string orderId, CancellationToken cancellationToken) =>
        Task.FromResult(orders.TryGetValue(orderId, out var stored) ? stored.View : null);

    private static OrderView View(OrderPlacedMessage m, OrderStatus status, int attempts, DateTimeOffset now) =>
        new(m.OrderId, m.CustomerId, status, m.Lines, m.TotalPence, null, null, attempts, m.PlacedAt, now);

    private sealed record Stored(OrderView View, string PayloadHash, DateTimeOffset? LeaseExpiresAt);
}

/// <summary>An idempotent payment provider that counts real charges and can be told to fail.</summary>
internal sealed class CountingPaymentGateway : IPaymentGateway
{
    private readonly Dictionary<string, PaymentResult> charges = [];
    private int failuresRemaining;

    public int ActualCharges => charges.Count;

    public int Calls { get; private set; }

    /// <summary>Runs once, just before the next charge: lets a test do something "while payment is in flight".</summary>
    public Func<Task>? BeforeNextCharge { get; set; }

    public void FailNext(int times) => failuresRemaining = times;

    public async Task<PaymentResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken)
    {
        Calls++;
        if (BeforeNextCharge is { } before)
        {
            BeforeNextCharge = null;
            await before();
        }

        if (failuresRemaining > 0)
        {
            failuresRemaining--;
            throw new PaymentGatewayUnavailableException("Simulated outage.");
        }

        if (!charges.TryGetValue(request.IdempotencyKey, out var result))
        {
            var approved = request.AmountPence <= 25_000;
            result = new PaymentResult($"pay_{charges.Count + 1}", approved, approved ? null : "Over limit.");
            charges[request.IdempotencyKey] = result;
        }

        return result;
    }
}

internal sealed class ScriptedFaultInjector : IFaultInjector
{
    public int CrashesRemaining { get; set; }

    public bool ShouldCrashAfterPayment()
    {
        if (CrashesRemaining == 0)
        {
            return false;
        }

        CrashesRemaining--;
        return true;
    }
}

internal sealed class RecordingPublisher : IOrderPublisher
{
    public List<OrderPlacedMessage> Published { get; } = [];

    public Task PublishAsync(OrderPlacedMessage message, CancellationToken cancellationToken)
    {
        Published.Add(message);
        return Task.CompletedTask;
    }
}

internal static class TestOrders
{
    public static OrderPlacedMessage Message(string key = "key-1", int quantity = 2, string sku = "BEANS-HOUSE-250G", int unitPrice = 850) =>
        new(
            OrderPlacedMessage.CurrentSchemaVersion,
            OrderId.From("cust-1", key),
            "cust-1",
            [new OrderLine(sku, quantity, unitPrice)],
            quantity * unitPrice,
            new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
}

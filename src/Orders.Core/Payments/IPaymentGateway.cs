namespace Orders.Core.Payments;

/// <summary>
/// Takes payment. Implementations must be idempotent on <see cref="ChargeRequest.IdempotencyKey"/>:
/// charging the same key twice returns the first result and does not charge again.
/// Transient failures are thrown as <see cref="PaymentGatewayUnavailableException"/>.
/// </summary>
public interface IPaymentGateway
{
    Task<PaymentResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken);
}

public sealed record ChargeRequest(string IdempotencyKey, string CustomerId, int AmountPence);

public sealed record PaymentResult(string PaymentId, bool Approved, string? DeclineReason);

/// <summary>The payment provider could not be reached or failed. Safe to retry.</summary>
public sealed class PaymentGatewayUnavailableException : Exception
{
    public PaymentGatewayUnavailableException()
    {
    }

    public PaymentGatewayUnavailableException(string message)
        : base(message)
    {
    }

    public PaymentGatewayUnavailableException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

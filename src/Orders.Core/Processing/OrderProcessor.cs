using Microsoft.Extensions.Logging;
using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Payments;

namespace Orders.Core.Processing;

/// <summary>
/// Processes one order message exactly once in effect, although SQS delivers at least once.
/// <list type="number">
/// <item>Claim the order with a conditional write. Duplicates and conflicts stop here.</item>
/// <item>Charge with the order id as the payment idempotency key, so a retry never charges twice.</item>
/// <item>Record the result, conditional on still holding the lease.</item>
/// </list>
/// A crash between any two steps is safe: the message is redelivered, the lease has expired, and the
/// repeated payment call returns the original charge.
/// </summary>
public sealed partial class OrderProcessor(
    IOrderRepository repository,
    IPaymentGateway payments,
    IFaultInjector faults,
    ProcessingOptions options,
    TimeProvider clock,
    ILogger<OrderProcessor> logger)
{
    public async Task<ProcessingOutcome> ProcessAsync(OrderPlacedMessage message, CancellationToken cancellationToken)
    {
        if (message.SchemaVersion != OrderPlacedMessage.CurrentSchemaVersion)
        {
            throw new NotSupportedException($"Unsupported message schema version {message.SchemaVersion}.");
        }

        var now = clock.GetUtcNow();
        var claim = await repository.TryClaimAsync(message, now, now.AddSeconds(options.LeaseSeconds), cancellationToken);

        switch (claim)
        {
            case ClaimResult.AlreadyCompleted completed:
                LogDuplicate(message.OrderId, completed.Order.Status);
                return ProcessingOutcome.Duplicate;

            case ClaimResult.HeldByAnother held:
                LogHeldByAnother(message.OrderId, held.LeaseExpiresAt);
                return ProcessingOutcome.RetryLater;

            case ClaimResult.PayloadMismatch:
                LogConflict(message.OrderId);
                return ProcessingOutcome.Conflict;
        }

        var attempt = ((ClaimResult.Claimed)claim).Attempt;
        LogClaimed(message.OrderId, attempt);

        var payment = await payments.ChargeAsync(
            new ChargeRequest(IdempotencyKey: message.OrderId, message.CustomerId, message.TotalPence),
            cancellationToken);

        if (faults.ShouldCrashAfterPayment())
        {
            throw new InjectedCrashException();
        }

        var status = payment.Approved ? OrderStatus.Confirmed : OrderStatus.Declined;
        if (!await repository.TryCompleteAsync(message.OrderId, attempt, status, payment, clock.GetUtcNow(), cancellationToken))
        {
            LogLostLease(message.OrderId, attempt);
            return ProcessingOutcome.LostLease;
        }

        LogCompleted(message.OrderId, status, payment.PaymentId);
        return payment.Approved ? ProcessingOutcome.Confirmed : ProcessingOutcome.Declined;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Order {OrderId} already {Status}; duplicate message acknowledged")]
    private partial void LogDuplicate(string orderId, OrderStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Order {OrderId} is being processed elsewhere until {LeaseExpiresAt}; will retry")]
    private partial void LogHeldByAnother(string orderId, DateTimeOffset leaseExpiresAt);

    [LoggerMessage(Level = LogLevel.Error, Message = "Order {OrderId} already exists with different contents; an Idempotency-Key was reused")]
    private partial void LogConflict(string orderId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Claimed order {OrderId}, attempt {Attempt}")]
    private partial void LogClaimed(string orderId, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Lost the lease on order {OrderId} (attempt {Attempt}); another processor completed it")]
    private partial void LogLostLease(string orderId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Order {OrderId} {Status}, payment {PaymentId}")]
    private partial void LogCompleted(string orderId, OrderStatus status, string paymentId);
}

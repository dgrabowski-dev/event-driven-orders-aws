using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Orders.Core.Orders;
using Orders.Core.Payments;
using Orders.Core.Processing;

namespace Orders.Tests;

/// <summary>
/// The delivery scenarios SQS can produce (duplicates, redelivery after a crash, a slow processor overtaken
/// by another) and what the processor must guarantee in each: one charge, one final status.
/// </summary>
public sealed class OrderProcessorTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOrderRepository repository = new();
    private readonly CountingPaymentGateway payments = new();
    private readonly ScriptedFaultInjector faults = new();
    private readonly OrderProcessor processor;
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public OrderProcessorTests() =>
        processor = new OrderProcessor(repository, payments, faults, new ProcessingOptions { LeaseSeconds = 60 }, clock, NullLogger<OrderProcessor>.Instance);

    [Fact]
    public async Task New_order_is_charged_once_and_confirmed()
    {
        var message = TestOrders.Message();

        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Confirmed, outcome);
        Assert.Equal(1, payments.ActualCharges);
        var order = await repository.GetAsync(message.OrderId, ct);
        Assert.Equal(OrderStatus.Confirmed, order!.Status);
        Assert.NotNull(order.PaymentId);
    }

    [Fact]
    public async Task Order_over_the_payment_limit_is_declined()
    {
        var message = TestOrders.Message(quantity: 10, sku: "BEANS-ESPRESSO-1KG", unitPrice: 2800);

        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Declined, outcome);
        Assert.Equal(OrderStatus.Declined, (await repository.GetAsync(message.OrderId, ct))!.Status);
    }

    [Fact]
    public async Task Duplicate_message_is_acknowledged_without_charging_again()
    {
        var message = TestOrders.Message();
        await processor.ProcessAsync(message, ct);

        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Duplicate, outcome);
        Assert.True(outcome.ShouldAcknowledge());
        Assert.Equal(1, payments.Calls);
    }

    [Fact]
    public async Task Client_retry_with_the_same_key_is_a_duplicate()
    {
        // Two API requests with the same Idempotency-Key produce two messages with the same order id.
        await processor.ProcessAsync(TestOrders.Message(key: "same"), ct);

        var outcome = await processor.ProcessAsync(TestOrders.Message(key: "same") with { PlacedAt = clock.GetUtcNow().AddSeconds(5) }, ct);

        Assert.Equal(ProcessingOutcome.Duplicate, outcome);
        Assert.Equal(1, payments.ActualCharges);
    }

    [Fact]
    public async Task Crash_after_payment_then_redelivery_confirms_without_a_second_charge()
    {
        var message = TestOrders.Message();
        faults.CrashesRemaining = 1;

        // First delivery: payment is taken, then the process dies before recording it.
        await Assert.ThrowsAsync<InjectedCrashException>(() => processor.ProcessAsync(message, ct));
        Assert.Equal(OrderStatus.Processing, (await repository.GetAsync(message.OrderId, ct))!.Status);

        // SQS redelivers after the visibility timeout, which is longer than the lease.
        clock.Advance(TimeSpan.FromSeconds(61));
        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Confirmed, outcome);
        Assert.Equal(2, payments.Calls);
        Assert.Equal(1, payments.ActualCharges);
        var order = await repository.GetAsync(message.OrderId, ct);
        Assert.Equal(2, order!.Attempts);
        Assert.Equal("pay_1", order.PaymentId);
    }

    [Fact]
    public async Task Redelivery_while_another_processor_holds_the_lease_is_retried_later()
    {
        var message = TestOrders.Message();
        payments.FailNext(1);
        await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(() => processor.ProcessAsync(message, ct));

        clock.Advance(TimeSpan.FromSeconds(30)); // lease still valid
        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.RetryLater, outcome);
        Assert.False(outcome.ShouldAcknowledge());
    }

    [Fact]
    public async Task Payment_outage_leaves_the_order_retryable_and_it_completes_later()
    {
        var message = TestOrders.Message();
        payments.FailNext(1);

        await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(() => processor.ProcessAsync(message, ct));
        clock.Advance(TimeSpan.FromSeconds(61));
        var outcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Confirmed, outcome);
        Assert.Equal(1, payments.ActualCharges);
    }

    [Fact]
    public async Task Slow_processor_overtaken_by_a_redelivery_cannot_overwrite_the_result()
    {
        var message = TestOrders.Message();
        var secondOutcome = (ProcessingOutcome?)null;

        // While the first processor waits on payment, its lease expires and a redelivery takes over.
        payments.BeforeNextCharge = async () =>
        {
            clock.Advance(TimeSpan.FromSeconds(61));
            secondOutcome = await processor.ProcessAsync(message, ct);
        };

        var firstOutcome = await processor.ProcessAsync(message, ct);

        Assert.Equal(ProcessingOutcome.Confirmed, secondOutcome);
        Assert.Equal(ProcessingOutcome.LostLease, firstOutcome);
        Assert.True(firstOutcome.ShouldAcknowledge());
        Assert.Equal(1, payments.ActualCharges);
        Assert.Equal(2, (await repository.GetAsync(message.OrderId, ct))!.Attempts);
    }

    [Fact]
    public async Task Reused_key_with_different_contents_is_a_conflict_and_not_charged()
    {
        await processor.ProcessAsync(TestOrders.Message(key: "reused", quantity: 1), ct);

        var outcome = await processor.ProcessAsync(TestOrders.Message(key: "reused", quantity: 3), ct);

        Assert.Equal(ProcessingOutcome.Conflict, outcome);
        Assert.Equal(1, payments.ActualCharges);
        Assert.Equal(1, (await repository.GetAsync(OrderId.From("cust-1", "reused"), ct))!.Lines[0].Quantity);
    }

    [Fact]
    public async Task Unknown_schema_version_is_rejected_before_any_side_effect()
    {
        var message = TestOrders.Message() with { SchemaVersion = 99 };

        await Assert.ThrowsAsync<NotSupportedException>(() => processor.ProcessAsync(message, ct));
        Assert.Null(await repository.GetAsync(message.OrderId, ct));
        Assert.Equal(0, payments.Calls);
    }
}

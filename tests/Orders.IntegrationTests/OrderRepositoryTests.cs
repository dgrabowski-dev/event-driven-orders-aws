using Microsoft.Extensions.DependencyInjection;
using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Payments;
using Orders.Core.Processing;

namespace Orders.IntegrationTests;

/// <summary>
/// The conditional writes behind idempotency, against a real DynamoDB engine. These are the rules the
/// unit tests' in-memory fake copies, so these tests are what keep that fake honest.
/// </summary>
public sealed class OrderRepositoryTests(AwsLocalFixture aws)
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Lease_lifecycle_matches_the_design()
    {
        var repository = (await aws.CreateEnvironmentAsync()).Services.GetRequiredService<IOrderRepository>();
        var message = Message("lifecycle");

        Assert.Equal(new ClaimResult.Claimed(1), await repository.TryClaimAsync(message, T0, T0.AddSeconds(60), ct));
        Assert.IsType<ClaimResult.HeldByAnother>(await repository.TryClaimAsync(message, T0.AddSeconds(30), T0.AddSeconds(90), ct));
        Assert.Equal(new ClaimResult.Claimed(2), await repository.TryClaimAsync(message, T0.AddSeconds(61), T0.AddSeconds(121), ct));

        var payment = new PaymentResult("pay_1", true, null);
        Assert.False(await repository.TryCompleteAsync(message.OrderId, 1, OrderStatus.Confirmed, payment, T0.AddSeconds(62), ct));
        Assert.True(await repository.TryCompleteAsync(message.OrderId, 2, OrderStatus.Confirmed, payment, T0.AddSeconds(62), ct));

        var completed = Assert.IsType<ClaimResult.AlreadyCompleted>(await repository.TryClaimAsync(message, T0.AddSeconds(200), T0.AddSeconds(260), ct));
        Assert.Equal(OrderStatus.Confirmed, completed.Order.Status);
    }

    [Fact]
    public async Task Same_order_id_with_different_contents_is_a_mismatch_even_after_the_lease_expires()
    {
        var repository = (await aws.CreateEnvironmentAsync()).Services.GetRequiredService<IOrderRepository>();
        await repository.TryClaimAsync(Message("mismatch", quantity: 1), T0, T0.AddSeconds(60), ct);

        var result = await repository.TryClaimAsync(Message("mismatch", quantity: 2), T0.AddSeconds(120), T0.AddSeconds(180), ct);

        Assert.IsType<ClaimResult.PayloadMismatch>(result);
    }

    [Fact]
    public async Task Stored_order_reads_back_with_every_field()
    {
        var repository = (await aws.CreateEnvironmentAsync()).Services.GetRequiredService<IOrderRepository>();
        var message = Message("read-back", quantity: 3);
        await repository.TryClaimAsync(message, T0, T0.AddSeconds(60), ct);
        await repository.TryCompleteAsync(message.OrderId, 1, OrderStatus.Declined, new PaymentResult("pay_2", false, "Too much"), T0.AddSeconds(1), ct);

        var order = await repository.GetAsync(message.OrderId, ct);

        Assert.NotNull(order);
        Assert.Equal(OrderStatus.Declined, order.Status);
        Assert.Equal("Too much", order.DeclineReason);
        Assert.Equal(new OrderLine("BEANS-HOUSE-250G", 3, 850), Assert.Single(order.Lines));
        Assert.Equal(message.PlacedAt, order.PlacedAt);
        Assert.Null(await repository.GetAsync(OrderId.From("nobody", "nothing"), ct));
    }

    internal static OrderPlacedMessage Message(string key, int quantity = 2) =>
        new(OrderPlacedMessage.CurrentSchemaVersion, OrderId.From("cust-1", key), "cust-1", [new OrderLine("BEANS-HOUSE-250G", quantity, 850)], quantity * 850, T0);
}

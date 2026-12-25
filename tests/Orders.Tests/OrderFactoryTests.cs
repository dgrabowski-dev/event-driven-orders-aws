using Microsoft.Extensions.Time.Testing;
using Orders.Core.Orders;

namespace Orders.Tests;

public sealed class OrderFactoryTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Prices_come_from_the_catalog()
    {
        var result = OrderFactory.Create(
            new PlaceOrderRequest("cust-1", [new PlaceOrderLine("BEANS-HOUSE-250G", 2), new PlaceOrderLine("FILTER-PAPERS-100", 1)]),
            "key-1",
            clock);

        Assert.True(result.Succeeded);
        Assert.Equal((2 * 850) + 450, result.Message!.TotalPence);
        Assert.Equal(clock.GetUtcNow(), result.Message.PlacedAt);
    }

    [Fact]
    public void Same_customer_and_key_give_the_same_order_id()
    {
        Assert.Equal(OrderId.From("cust-1", "key-1"), OrderId.From("cust-1", "key-1"));
        Assert.NotEqual(OrderId.From("cust-1", "key-1"), OrderId.From("cust-1", "key-2"));
    }

    [Fact]
    public void Keys_are_scoped_to_the_customer()
    {
        Assert.NotEqual(OrderId.From("cust-1", "key-1"), OrderId.From("cust-2", "key-1"));
    }

    [Fact]
    public void Generated_ids_are_valid_and_other_strings_are_not()
    {
        Assert.True(OrderId.IsValid(OrderId.From("cust-1", "key-1")));
        Assert.False(OrderId.IsValid("ord_../../etc"));
        Assert.False(OrderId.IsValid("anything"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Idempotency_key_is_required(string? key)
    {
        var result = OrderFactory.Create(new PlaceOrderRequest("cust-1", [new PlaceOrderLine("GRINDER-HAND", 1)]), key, clock);

        Assert.False(result.Succeeded);
        Assert.Contains("Idempotency-Key", result.Errors.Keys);
    }

    [Fact]
    public void Unknown_products_bad_quantities_and_repeated_lines_are_rejected()
    {
        var result = OrderFactory.Create(
            new PlaceOrderRequest("cust-1",
            [
                new PlaceOrderLine("NOT-A-PRODUCT", 1),
                new PlaceOrderLine("GRINDER-HAND", 0),
                new PlaceOrderLine("BEANS-HOUSE-250G", 1),
                new PlaceOrderLine("BEANS-HOUSE-250G", 2),
            ]),
            "key-1",
            clock);

        Assert.False(result.Succeeded);
        Assert.Equal(["lines[0].sku", "lines[1].quantity", "lines[3].sku"], result.Errors.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_order_needs_at_least_one_line_and_a_customer()
    {
        var result = OrderFactory.Create(new PlaceOrderRequest(null, []), "key-1", clock);

        Assert.Contains("customerId", result.Errors.Keys);
        Assert.Contains("lines", result.Errors.Keys);
    }

    [Fact]
    public void Payload_hash_ignores_line_order_and_placement_time()
    {
        var a = TestOrders.Message() with { Lines = [new("A", 1, 100), new("B", 2, 200)] };
        var b = a with { Lines = [new("B", 2, 200), new("A", 1, 100)], PlacedAt = a.PlacedAt.AddMinutes(1) };

        Assert.Equal(a.PayloadHash(), b.PayloadHash());
        Assert.NotEqual(a.PayloadHash(), (a with { Lines = [new("A", 2, 100), new("B", 2, 200)] }).PayloadHash());
    }
}

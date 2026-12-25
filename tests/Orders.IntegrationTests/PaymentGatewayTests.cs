using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.DependencyInjection;
using Orders.Core.Payments;
using Orders.Infrastructure.Payments;

namespace Orders.IntegrationTests;

public sealed class PaymentGatewayTests(AwsLocalFixture aws)
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Charging_the_same_key_twice_returns_the_first_charge()
    {
        var environment = await aws.CreateEnvironmentAsync();
        var gateway = environment.Services.GetRequiredService<SimulatedPaymentGateway>();

        var first = await gateway.ChargeAsync(new ChargeRequest("ord_same", "cust-1", 1_000), ct);
        var second = await gateway.ChargeAsync(new ChargeRequest("ord_same", "cust-1", 1_000), ct);

        Assert.Equal(first, second);
        Assert.Equal(1, (await aws.Dynamo.ScanAsync(new ScanRequest { TableName = environment.PaymentsTable }, ct)).Count);
    }

    [Fact]
    public async Task Amounts_over_the_limit_are_declined()
    {
        var gateway = (await aws.CreateEnvironmentAsync()).Services.GetRequiredService<SimulatedPaymentGateway>();

        var result = await gateway.ChargeAsync(new ChargeRequest("ord_big", "cust-1", SimulatedPaymentGateway.DeclineAbovePence + 1), ct);

        Assert.False(result.Approved);
        Assert.NotNull(result.DeclineReason);
    }
}

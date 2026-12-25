using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Options;
using Orders.Core.Payments;

namespace Orders.Infrastructure.Payments;

/// <summary>
/// Stands in for a card payment provider. Like real providers (for example Stripe's Idempotency-Key),
/// it remembers each idempotency key, and a repeated charge returns the original result instead of
/// charging again. It keeps that memory in its own DynamoDB table, so it holds across Lambda instances.
/// Orders over <see cref="DeclineAbovePence"/> are declined, to exercise the declined path.
/// </summary>
internal sealed class SimulatedPaymentGateway(IAmazonDynamoDB dynamo, IOptions<OrdersResourceOptions> options) : IPaymentGateway
{
    public const int DeclineAbovePence = 25_000;

    private readonly string tableName = options.Value.PaymentsTableName;

    public async Task<PaymentResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken)
    {
        var approved = request.AmountPence <= DeclineAbovePence;
        var result = new PaymentResult(
            PaymentId: "pay_" + Guid.NewGuid().ToString("N")[..20],
            Approved: approved,
            DeclineReason: approved ? null : "Amount exceeds the simulated fraud limit.");

        var item = new Dictionary<string, AttributeValue>
        {
            ["pk"] = new() { S = request.IdempotencyKey },
            ["PaymentId"] = new() { S = result.PaymentId },
            ["Approved"] = new() { BOOL = result.Approved },
            ["AmountPence"] = new() { N = request.AmountPence.ToString(System.Globalization.CultureInfo.InvariantCulture) },
        };
        if (result.DeclineReason is not null)
        {
            item["DeclineReason"] = new() { S = result.DeclineReason };
        }

        try
        {
            await dynamo.PutItemAsync(
                new PutItemRequest { TableName = tableName, Item = item, ConditionExpression = "attribute_not_exists(pk)" },
                cancellationToken);
            return result;
        }
        catch (ConditionalCheckFailedException)
        {
            // Seen this key before: return the original charge.
            var existing = await dynamo.GetItemAsync(
                new GetItemRequest { TableName = tableName, Key = new() { ["pk"] = new() { S = request.IdempotencyKey } }, ConsistentRead = true },
                cancellationToken);
            return new PaymentResult(
                existing.Item["PaymentId"].S,
                existing.Item["Approved"].BOOL == true,
                existing.Item.TryGetValue("DeclineReason", out var reason) ? reason.S : null);
        }
        catch (AmazonDynamoDBException ex) when (ex is not ConditionalCheckFailedException)
        {
            throw new PaymentGatewayUnavailableException("The payment provider is unavailable.", ex);
        }
    }
}

using System.Globalization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Microsoft.Extensions.Options;
using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Payments;
using Orders.Core.Processing;
using static Orders.Infrastructure.DynamoDb.OrderItem;

namespace Orders.Infrastructure.DynamoDb;

/// <summary>Idempotency and leases with DynamoDB conditional writes.</summary>
internal sealed class DynamoOrderRepository(IAmazonDynamoDB dynamo, IOptions<OrdersResourceOptions> options) : IOrderRepository
{
    private readonly string tableName = options.Value.TableName;

    public async Task<ClaimResult> TryClaimAsync(OrderPlacedMessage message, DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken)
    {
        var request = new UpdateItemRequest
        {
            TableName = tableName,
            Key = KeyOf(message.OrderId),
            // Creates the item if it is new. ADD increments the attempt counter, which is the fencing token.
            // Every attribute goes through a #name placeholder: Status and Lines are DynamoDB reserved words, and a
            // bare reserved word fails the whole request (found by the integration tests against DynamoDB Local).
            UpdateExpression =
                "SET #status = :processing, #lease = :lease, #customer = :customer, #lines = :lines, " +
                "#total = :total, #hash = :hash, #placed = :placed, #updated = :now ADD #attempts :one",
            // New order, or an abandoned attempt at the same order whose lease has run out.
            ConditionExpression =
                "attribute_not_exists(#pk) OR (#status = :processing AND #lease < :nowMs AND #hash = :hash)",
            ExpressionAttributeNames = new()
            {
                ["#pk"] = "pk",
                ["#status"] = "Status",
                ["#lease"] = "LeaseExpiresAt",
                ["#customer"] = "CustomerId",
                ["#lines"] = "Lines",
                ["#total"] = "TotalPence",
                ["#hash"] = "PayloadHash",
                ["#placed"] = "PlacedAt",
                ["#updated"] = "UpdatedAt",
                ["#attempts"] = "Attempts",
            },
            ExpressionAttributeValues = new()
            {
                [":processing"] = S(nameof(OrderStatus.Processing)),
                [":lease"] = N(leaseExpiresAt.ToUnixTimeMilliseconds()),
                [":nowMs"] = N(now.ToUnixTimeMilliseconds()),
                [":customer"] = S(message.CustomerId),
                [":lines"] = Lines(message.Lines),
                [":total"] = N(message.TotalPence),
                [":hash"] = S(message.PayloadHash()),
                [":placed"] = Time(message.PlacedAt),
                [":now"] = Time(now),
                [":one"] = N(1),
            },
            ReturnValues = ReturnValue.UPDATED_NEW,
        };

        try
        {
            var response = await dynamo.UpdateItemAsync(request, cancellationToken);
            return new ClaimResult.Claimed(int.Parse(response.Attributes["Attempts"].N, CultureInfo.InvariantCulture));
        }
        catch (ConditionalCheckFailedException)
        {
            return await ExplainFailedClaimAsync(message, cancellationToken);
        }
    }

    public async Task<bool> TryCompleteAsync(string orderId, int attempt, OrderStatus status, PaymentResult payment, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, AttributeValue>
        {
            [":status"] = S(status.ToString()),
            [":processing"] = S(nameof(OrderStatus.Processing)),
            [":attempt"] = N(attempt),
            [":payment"] = S(payment.PaymentId),
            [":now"] = Time(now),
        };
        var names = new Dictionary<string, string>
        {
            ["#status"] = "Status",
            ["#payment"] = "PaymentId",
            ["#updated"] = "UpdatedAt",
            ["#lease"] = "LeaseExpiresAt",
            ["#attempts"] = "Attempts",
        };
        var set = "SET #status = :status, #payment = :payment, #updated = :now";
        if (payment.DeclineReason is not null)
        {
            // Added only when used: DynamoDB rejects a request that defines a name or value it does not use.
            set += ", #reason = :reason";
            names["#reason"] = "DeclineReason";
            values[":reason"] = S(payment.DeclineReason);
        }

        try
        {
            await dynamo.UpdateItemAsync(
                new UpdateItemRequest
                {
                    TableName = tableName,
                    Key = KeyOf(orderId),
                    UpdateExpression = set + " REMOVE #lease",
                    // The fencing check: only the attempt that holds the lease may finish the order.
                    ConditionExpression = "#status = :processing AND #attempts = :attempt",
                    ExpressionAttributeNames = names,
                    ExpressionAttributeValues = values,
                },
                cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    public async Task<OrderView?> GetAsync(string orderId, CancellationToken cancellationToken)
    {
        var item = await GetItemAsync(orderId, cancellationToken);
        return item is null ? null : ToView(item);
    }

    private async Task<ClaimResult> ExplainFailedClaimAsync(OrderPlacedMessage message, CancellationToken cancellationToken)
    {
        // The condition failed, so the item exists. Read it to find out why.
        var item = await GetItemAsync(message.OrderId, cancellationToken)
            ?? throw new InvalidOperationException($"Claim on {message.OrderId} failed but the item does not exist.");

        var existing = ToView(item);
        if (item["PayloadHash"].S != message.PayloadHash())
        {
            return new ClaimResult.PayloadMismatch(existing);
        }

        if (existing.Status != OrderStatus.Processing)
        {
            return new ClaimResult.AlreadyCompleted(existing);
        }

        var leaseMs = long.Parse(item["LeaseExpiresAt"].N, CultureInfo.InvariantCulture);
        return new ClaimResult.HeldByAnother(DateTimeOffset.FromUnixTimeMilliseconds(leaseMs));
    }

    private async Task<Dictionary<string, AttributeValue>?> GetItemAsync(string orderId, CancellationToken cancellationToken)
    {
        var response = await dynamo.GetItemAsync(
            new GetItemRequest { TableName = tableName, Key = KeyOf(orderId), ConsistentRead = true },
            cancellationToken);
        return response.Item is { Count: > 0 } item ? item : null;
    }
}

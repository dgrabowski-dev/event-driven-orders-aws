using System.Diagnostics;
using Amazon.DynamoDBv2.Model;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.TestUtilities;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Processing;
using Orders.Infrastructure.Telemetry;
using Orders.Processor;

namespace Orders.IntegrationTests;

/// <summary>
/// The whole pipeline on real queue and table engines: publish, receive, process with the Lambda handler,
/// delete what succeeded. This loop is what Lambda's SQS event source mapping does in AWS.
/// </summary>
public sealed class PipelineTests(AwsLocalFixture aws)
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Published_order_is_processed_once_even_when_delivered_twice()
    {
        var environment = await aws.CreateEnvironmentAsync();
        var publisher = environment.Services.GetRequiredService<IOrderPublisher>();
        var message = OrderRepositoryTests.Message("end-to-end") with { PlacedAt = DateTimeOffset.UtcNow };

        await publisher.PublishAsync(message, ct);
        await publisher.PublishAsync(message, ct); // a client retry, or SQS at-least-once delivery
        var failures = await DeliverAsync(environment, expected: 2);

        Assert.Empty(failures);
        var order = await environment.Services.GetRequiredService<IOrderRepository>().GetAsync(message.OrderId, ct);
        Assert.Equal(OrderStatus.Confirmed, order!.Status);
        Assert.Equal(1, (await aws.Dynamo.ScanAsync(new ScanRequest { TableName = environment.PaymentsTable }, ct)).Count);
    }

    [Fact]
    public async Task Trace_context_travels_in_the_message_attributes()
    {
        var environment = await aws.CreateEnvironmentAsync();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OrdersTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var request = new Activity("api request").SetIdFormat(ActivityIdFormat.W3C).Start();

        await environment.Services.GetRequiredService<IOrderPublisher>().PublishAsync(OrderRepositoryTests.Message("traced"), ct);
        var received = await aws.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest
        {
            QueueUrl = environment.QueueUrl,
            MessageAttributeNames = ["All"],
            WaitTimeSeconds = 5,
        }, ct);

        var traceparent = Assert.Single(received.Messages).MessageAttributes["traceparent"].StringValue;
        Assert.Contains(request.TraceId.ToString(), traceparent, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Message_that_can_never_succeed_ends_up_in_the_dead_letter_queue()
    {
        var environment = await aws.CreateEnvironmentAsync(maxReceiveCount: 2, visibilityTimeoutSeconds: 1);
        await aws.Sqs.SendMessageAsync(environment.QueueUrl, "{ this is not an order", ct);

        // Keep delivering, as Lambda would, until SQS gives up on the message.
        GetQueueAttributesResponse? dlq = null;
        for (var i = 0; i < 15; i++)
        {
            await DeliverAsync(environment, expected: 0);
            dlq = await aws.Sqs.GetQueueAttributesAsync(environment.DeadLetterQueueUrl, ["ApproximateNumberOfMessages"], ct);
            if (dlq.ApproximateNumberOfMessages > 0)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), ct);
        }

        Assert.Equal(1, dlq!.ApproximateNumberOfMessages);
    }

    [Fact]
    public async Task Crash_after_payment_is_recovered_on_redelivery_without_a_second_charge()
    {
        var environment = await aws.CreateEnvironmentAsync(
            visibilityTimeoutSeconds: 3,
            settings: new Dictionary<string, string?>
            {
                ["FaultInjection:CrashAfterPaymentRate"] = "1",
                ["Processing:LeaseSeconds"] = "2",
            });
        var message = OrderRepositoryTests.Message("crash") with { PlacedAt = DateTimeOffset.UtcNow };
        await environment.Services.GetRequiredService<IOrderPublisher>().PublishAsync(message, ct);

        // Every attempt crashes after payment, so the order stays Processing, but each retry reuses the charge.
        await DeliverAsync(environment, expected: 1);
        await Task.Delay(TimeSpan.FromSeconds(4), ct);
        await DeliverAsync(environment, expected: 1);

        var order = await environment.Services.GetRequiredService<IOrderRepository>().GetAsync(message.OrderId, ct);
        Assert.Equal(OrderStatus.Processing, order!.Status);
        Assert.Equal(2, order.Attempts);
        Assert.Equal(1, (await aws.Dynamo.ScanAsync(new ScanRequest { TableName = environment.PaymentsTable }, ct)).Count);
    }

    /// <summary>One poll of the queue, handled by the real Lambda handler. Returns the ids reported as failed.</summary>
    private async Task<IReadOnlyList<string>> DeliverAsync(TestEnvironment environment, int expected)
    {
        var messages = new List<Message>();
        for (var i = 0; i < 5 && (messages.Count < expected || (expected == 0 && i == 0)); i++)
        {
            var received = await aws.Sqs.ReceiveMessageAsync(new ReceiveMessageRequest
            {
                QueueUrl = environment.QueueUrl,
                MaxNumberOfMessages = 10,
                WaitTimeSeconds = 2,
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = ["All"],
            }, ct);
            messages.AddRange(received.Messages ?? []);
        }

        if (messages.Count == 0)
        {
            return [];
        }

        var function = new ProcessorFunction(environment.Services);
        var response = await function.FunctionHandler(
            new SQSEvent
            {
                Records = messages.Select(m => new SQSEvent.SQSMessage
                {
                    MessageId = m.MessageId,
                    Body = m.Body,
                    Attributes = m.Attributes ?? [],
                    MessageAttributes = (m.MessageAttributes ?? []).ToDictionary(
                        a => a.Key,
                        a => new SQSEvent.MessageAttribute { DataType = a.Value.DataType, StringValue = a.Value.StringValue }),
                }).ToList(),
            },
            new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(30) });

        var failed = response.BatchItemFailures.Select(f => f.ItemIdentifier).ToList();
        foreach (var message in messages.Where(m => !failed.Contains(m.MessageId)))
        {
            await aws.Sqs.DeleteMessageAsync(environment.QueueUrl, message.ReceiptHandle, ct);
        }

        return failed;
    }
}

using System.Diagnostics;
using System.Text.Json;
using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Orders.Core.Messaging;
using Orders.Core.Payments;
using Orders.Core.Processing;
using Orders.Infrastructure.Sqs;
using Orders.Infrastructure.Telemetry;
using Orders.Processor;

namespace Orders.Tests;

/// <summary>Batch handling in the Lambda: only failed messages are reported, so only they are redelivered.</summary>
public sealed class ProcessorFunctionTests
{
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    private readonly InMemoryOrderRepository repository = new();
    private readonly CountingPaymentGateway payments = new();
    private readonly ProcessorFunction function;

    public ProcessorFunctionTests()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOrderRepository>(repository)
            .AddSingleton<IPaymentGateway>(payments)
            .AddSingleton<IFaultInjector>(new ScriptedFaultInjector())
            .AddSingleton(new ProcessingOptions { LeaseSeconds = 60 })
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<OrderProcessor>()
            .BuildServiceProvider();
        function = new ProcessorFunction(services);
    }

    [Fact]
    public async Task Only_failed_messages_are_reported_back_to_SQS()
    {
        var held = TestOrders.Message(key: "held");
        await repository.TryClaimAsync(held, clock.GetUtcNow(), clock.GetUtcNow().AddMinutes(1), TestContext.Current.CancellationToken);

        var response = await function.FunctionHandler(
            new SQSEvent { Records = [Record("ok", TestOrders.Message(key: "ok")), Record("bad-json", "{not json"), Record("held", held)] },
            new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(30) });

        Assert.Equal(["bad-json", "held"], response.BatchItemFailures.Select(f => f.ItemIdentifier).Order(StringComparer.Ordinal));
        Assert.Equal(1, payments.ActualCharges);
    }

    [Fact]
    public async Task Processing_continues_the_trace_of_the_request_that_queued_the_message()
    {
        var traceId = ActivityTraceId.CreateRandom();
        var captured = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == OrdersTelemetry.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = captured.Add,
        };
        ActivitySource.AddActivityListener(listener);

        var record = Record("traced", TestOrders.Message());
        record.MessageAttributes["traceparent"] = new SQSEvent.MessageAttribute
        {
            DataType = "String",
            StringValue = $"00-{traceId}-{ActivitySpanId.CreateRandom()}-01",
        };

        await function.FunctionHandler(new SQSEvent { Records = [record] }, new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(30) });

        var processing = Assert.Single(captured, a => a.OperationName == "orders process");
        Assert.Equal(traceId, processing.TraceId);
        Assert.Equal(ActivityKind.Consumer, processing.Kind);
        Assert.Equal("Confirmed", processing.GetTagItem("order.outcome"));
    }

    private static SQSEvent.SQSMessage Record(string id, OrderPlacedMessage message) =>
        Record(id, JsonSerializer.Serialize(message, OrdersJson.Options));

    private static SQSEvent.SQSMessage Record(string id, string body) => new()
    {
        MessageId = id,
        Body = body,
        Attributes = new() { ["ApproximateReceiveCount"] = "1" },
        MessageAttributes = [],
    };
}

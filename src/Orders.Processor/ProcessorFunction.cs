using System.Diagnostics;
using System.Text.Json;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.SQSEvents;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Trace;
using Orders.Core.Messaging;
using Orders.Core.Processing;
using Orders.Infrastructure;
using Orders.Infrastructure.Sqs;
using Orders.Infrastructure.Telemetry;

[assembly: LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]

namespace Orders.Processor;

/// <summary>
/// SQS-triggered Lambda. Each message is processed on its own, and only the failed ones are reported back,
/// so one bad message does not make SQS redeliver the whole batch.
/// </summary>
public sealed partial class ProcessorFunction
{
    private static readonly TimeSpan ShutdownMargin = TimeSpan.FromSeconds(2);

    private readonly OrderProcessor processor;
    private readonly ILogger<ProcessorFunction> logger;
    private readonly TracerProvider? tracerProvider;

    /// <summary>Used by Lambda. Services are built once per execution environment, not per invocation.</summary>
    public ProcessorFunction()
        : this(BuildServices())
    {
    }

    public ProcessorFunction(IServiceProvider services)
    {
        processor = services.GetRequiredService<OrderProcessor>();
        logger = services.GetRequiredService<ILogger<ProcessorFunction>>();
        tracerProvider = services.GetService<TracerProvider>();
    }

    public async Task<SQSBatchResponse> FunctionHandler(SQSEvent sqsEvent, ILambdaContext context)
    {
        // Stop before Lambda's hard timeout, so unfinished messages are reported as failed rather than lost in a timeout.
        using var timeout = new CancellationTokenSource(context.RemainingTime > ShutdownMargin ? context.RemainingTime - ShutdownMargin : context.RemainingTime);
        var failures = new List<SQSBatchResponse.BatchItemFailure>();

        foreach (var record in sqsEvent.Records)
        {
            if (!await ProcessRecordAsync(record, timeout.Token))
            {
                failures.Add(new SQSBatchResponse.BatchItemFailure { ItemIdentifier = record.MessageId });
            }
        }

        tracerProvider?.ForceFlush();
        return new SQSBatchResponse(failures);
    }

    private async Task<bool> ProcessRecordAsync(SQSEvent.SQSMessage record, CancellationToken cancellationToken)
    {
        // Continue the trace started by the API request that queued this message.
        var parent = TraceContextPropagation.Extract(
            (record.MessageAttributes ?? []).Where(a => a.Value.StringValue is not null).ToDictionary(a => a.Key, a => a.Value.StringValue));
        using var activity = OrdersTelemetry.ActivitySource.StartActivity("orders process", ActivityKind.Consumer, parent);
        activity?.SetTag("messaging.system", "aws_sqs");
        activity?.SetTag("messaging.message.id", record.MessageId);

        using var scope = logger.BeginScope(new Dictionary<string, object?> { ["MessageId"] = record.MessageId });
        try
        {
            var message = JsonSerializer.Deserialize<OrderPlacedMessage>(record.Body, OrdersJson.Options)
                ?? throw new JsonException("Message body was null.");
            activity?.SetTag("order.id", message.OrderId);

            var outcome = await processor.ProcessAsync(message, cancellationToken);
            activity?.SetTag("order.outcome", outcome.ToString());
            OrdersTelemetry.MessagesProcessed.Add(1, new KeyValuePair<string, object?>("outcome", outcome.ToString()));
            return outcome.ShouldAcknowledge();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Left on the queue: SQS redelivers it after the visibility timeout, and moves it to the
            // dead-letter queue after the maximum receive count. This includes messages that can never
            // succeed (bad JSON, unknown schema): they are not dropped, so a person can inspect them there.
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            OrdersTelemetry.MessagesFailed.Add(1, new KeyValuePair<string, object?>("exception", ex.GetType().Name));
            LogFailed(ex, record.MessageId, ReceiveCount(record));
            return false;
        }
    }

    private static string ReceiveCount(SQSEvent.SQSMessage record) =>
        record.Attributes is not null && record.Attributes.TryGetValue("ApproximateReceiveCount", out var count) ? count : "?";

    private static ServiceProvider BuildServices()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddJsonConsole(o => o.IncludeScopes = true));
        services.AddOrdersResources(configuration);
        services.AddOrderProcessing(configuration);
        services.AddOrdersTelemetry("orders-processor");
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });

        // Outside a host nothing starts OpenTelemetry automatically, so resolve the providers here.
        _ = provider.GetService<TracerProvider>();
        _ = provider.GetService<OpenTelemetry.Metrics.MeterProvider>();
        return provider;
    }

    [LoggerMessage(Level = Microsoft.Extensions.Logging.LogLevel.Error, Message = "Message {MessageId} failed (receive count {ReceiveCount}); left on the queue for retry")]
    private partial void LogFailed(Exception exception, string messageId, string receiveCount);
}

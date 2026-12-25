using Amazon.DynamoDBv2;
using Amazon.SQS;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Orders.Core.Messaging;
using Orders.Core.Payments;
using Orders.Core.Processing;
using Orders.Infrastructure.DynamoDb;
using Orders.Infrastructure.Payments;
using Orders.Infrastructure.Resilience;
using Orders.Infrastructure.Sqs;
using Orders.Infrastructure.Telemetry;
using Polly;

namespace Orders.Infrastructure;

public static class DependencyInjection
{
    /// <summary>
    /// AWS clients. Endpoints, region and credentials come from the standard AWS environment variables,
    /// so the same code talks to AWS in Lambda and to DynamoDB Local and ElasticMQ on a laptop
    /// (AWS_ENDPOINT_URL_DYNAMODB, AWS_ENDPOINT_URL_SQS).
    /// </summary>
    public static IServiceCollection AddOrdersResources(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OrdersResourceOptions>()
            .Bind(configuration.GetSection(OrdersResourceOptions.Section))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddSingleton<IAmazonDynamoDB, AmazonDynamoDBClient>();
        services.AddSingleton<IAmazonSQS, AmazonSQSClient>();
        services.AddSingleton<IOrderRepository, DynamoOrderRepository>();
        services.AddSingleton<IOrderPublisher, SqsOrderPublisher>();
        return services;
    }

    public static IServiceCollection AddOrderProcessing(this IServiceCollection services, IConfiguration configuration)
    {
        var processing = Bind<ProcessingOptions>(configuration, ProcessingOptions.Section);
        var faults = Bind<FaultInjectionOptions>(configuration, FaultInjectionOptions.Section);
        var resilience = Bind<PaymentResilienceOptions>(configuration, PaymentResilienceOptions.Section);

        services.AddSingleton(processing);
        services.AddSingleton(faults);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IFaultInjector, RandomFaultInjector>();
        services.AddSingleton<SimulatedPaymentGateway>();
        services.AddSingleton<IPaymentGateway, ResilientPaymentGateway>();
        services.AddResiliencePipeline(PaymentPipeline.Name, builder => PaymentPipeline.Configure(builder, resilience, faults));
        services.AddSingleton<OrderProcessor>();
        return services;
    }

    /// <summary>
    /// Traces and metrics, exported over OTLP only when OTEL_EXPORTER_OTLP_ENDPOINT is set: the Aspire
    /// dashboard locally, or the ADOT collector layer in Lambda. In Lambda each span is exported as it ends,
    /// because the process is frozen between invocations and a batch might never be sent.
    /// </summary>
    public static IServiceCollection AddOrdersTelemetry(this IServiceCollection services, string serviceName, Action<TracerProviderBuilder>? configureTracing = null)
    {
        var otlpEnabled = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"));
        var inLambda = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AWS_LAMBDA_FUNCTION_NAME"));

        services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing.AddSource(OrdersTelemetry.Name).AddAWSInstrumentation();
                configureTracing?.Invoke(tracing);
                if (otlpEnabled)
                {
                    tracing.AddOtlpExporter(o => o.ExportProcessorType = inLambda ? ExportProcessorType.Simple : ExportProcessorType.Batch);
                }
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(OrdersTelemetry.Name);
                if (otlpEnabled)
                {
                    metrics.AddOtlpExporter();
                }
            });
        return services;
    }

    private static T Bind<T>(IConfiguration configuration, string section)
        where T : class, new()
    {
        var options = configuration.GetSection(section).Get<T>() ?? new T();
        System.ComponentModel.DataAnnotations.Validator.ValidateObject(options, new(options), validateAllProperties: true);
        return options;
    }
}

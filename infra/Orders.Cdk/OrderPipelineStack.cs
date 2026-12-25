using Amazon.CDK;
using Amazon.CDK.AWS.Apigatewayv2;
using Amazon.CDK.AWS.CloudWatch;
using Amazon.CDK.AWS.CloudWatch.Actions;
using Amazon.CDK.AWS.DynamoDB;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Lambda.EventSources;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.SNS;
using Amazon.CDK.AWS.SNS.Subscriptions;
using Amazon.CDK.AWS.SQS;
using Amazon.CDK.AwsApigatewayv2Integrations;
using Constructs;
using Attribute = Amazon.CDK.AWS.DynamoDB.Attribute;

namespace Orders.Cdk;

public sealed class OrderPipelineStackProps : StackProps
{
    public required Code ApiCode { get; init; }

    public required Code ProcessorCode { get; init; }

    /// <summary>Optional address for alarm emails.</summary>
    public string? AlarmEmail { get; init; }

    /// <summary>Optional AWS Distro for OpenTelemetry collector layer, to send traces to X-Ray.</summary>
    public string? AdotCollectorLayerArn { get; init; }
}

/// <summary>
/// HTTP API -> API Lambda -> SQS -> processor Lambda -> DynamoDB, with a dead-letter queue and alarms.
/// The timings below depend on each other.
/// </summary>
public sealed class OrderPipelineStack : Stack
{
    /// <summary>Longest a single processor invocation may run.</summary>
    public static readonly Duration ProcessorTimeout = Duration.Seconds(30);

    /// <summary>How long a processor owns an order. Longer than an invocation, so a live processor never loses it.</summary>
    public const int LeaseSeconds = 60;

    /// <summary>
    /// AWS recommends at least six times the function timeout. It is also longer than the lease, so a
    /// redelivered message always finds the previous attempt's lease expired.
    /// </summary>
    public static readonly Duration QueueVisibilityTimeout = Duration.Seconds(180);

    public const int MaxReceiveCount = 5;

    public OrderPipelineStack(Construct scope, string id, OrderPipelineStackProps props)
        : base(scope, id, props)
    {
        var orders = new Table(this, "OrdersTable", new TableProps
        {
            PartitionKey = new Attribute { Name = "pk", Type = AttributeType.STRING },
            BillingMode = BillingMode.PAY_PER_REQUEST,
            PointInTimeRecoverySpecification = new PointInTimeRecoverySpecification { PointInTimeRecoveryEnabled = true },
            Encryption = TableEncryption.AWS_MANAGED,
            // A sample that should cost nothing when torn down. A real orders table would use RETAIN.
            RemovalPolicy = RemovalPolicy.DESTROY,
        });

        var payments = new Table(this, "SimulatedPaymentsTable", new TableProps
        {
            PartitionKey = new Attribute { Name = "pk", Type = AttributeType.STRING },
            BillingMode = BillingMode.PAY_PER_REQUEST,
            RemovalPolicy = RemovalPolicy.DESTROY,
        });

        var deadLetters = new Queue(this, "OrdersDeadLetterQueue", new QueueProps
        {
            RetentionPeriod = Duration.Days(14),
            Encryption = QueueEncryption.SQS_MANAGED,
            EnforceSSL = true,
        });

        var queue = new Queue(this, "OrdersQueue", new QueueProps
        {
            VisibilityTimeout = QueueVisibilityTimeout,
            RetentionPeriod = Duration.Days(4),
            Encryption = QueueEncryption.SQS_MANAGED,
            EnforceSSL = true,
            DeadLetterQueue = new DeadLetterQueue { Queue = deadLetters, MaxReceiveCount = MaxReceiveCount },
        });

        var environment = new Dictionary<string, string>
        {
            ["Orders__TableName"] = orders.TableName,
            ["Orders__PaymentsTableName"] = payments.TableName,
            ["Orders__QueueUrl"] = queue.QueueUrl,
        };

        var processor = CreateFunction("Processor", props.ProcessorCode, "Orders.Processor::Orders.Processor.ProcessorFunction::FunctionHandler", ProcessorTimeout, environment, props);
        processor.AddEnvironment("Processing__LeaseSeconds", LeaseSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        processor.AddEventSource(new SqsEventSource(queue, new SqsEventSourceProps
        {
            BatchSize = 10,
            MaxBatchingWindow = Duration.Seconds(1),
            ReportBatchItemFailures = true,
            // Caps how hard a backlog can hit DynamoDB and the payment provider.
            MaxConcurrency = 5,
        }));

        // An executable assembly: the handler is just the assembly name.
        var api = CreateFunction("Api", props.ApiCode, "Orders.Api", Duration.Seconds(10), environment, props);

        // Least privilege: the API only sends messages and reads orders. Only the processor writes.
        queue.GrantSendMessages(api);
        orders.GrantReadData(api);
        orders.GrantReadWriteData(processor);
        payments.GrantReadWriteData(processor);

        var httpApi = new HttpApi(this, "OrdersHttpApi", new HttpApiProps
        {
            DefaultIntegration = new HttpLambdaIntegration("ApiIntegration", api),
            CreateDefaultStage = false,
        });
        httpApi.AddStage("DefaultStage", new HttpStageOptions
        {
            StageName = "$default",
            AutoDeploy = true,
            Throttle = new ThrottleSettings { RateLimit = 50, BurstLimit = 100 },
        });

        AddAlarms(queue, deadLetters, processor, props.AlarmEmail);

        _ = new CfnOutput(this, "ApiUrl", new CfnOutputProps { Value = httpApi.ApiEndpoint });
        _ = new CfnOutput(this, "QueueUrl", new CfnOutputProps { Value = queue.QueueUrl });
        _ = new CfnOutput(this, "DeadLetterQueueUrl", new CfnOutputProps { Value = deadLetters.QueueUrl });
    }

    private Function CreateFunction(string name, Code code, string handler, Duration timeout, Dictionary<string, string> environment, OrderPipelineStackProps props)
    {
        var function = new Function(this, name + "Function", new FunctionProps
        {
            Runtime = Runtime.DOTNET_10,
            Architecture = Architecture.ARM_64,
            Code = code,
            Handler = handler,
            MemorySize = 512,
            Timeout = timeout,
            Environment = new Dictionary<string, string>(environment),
            LoggingFormat = LoggingFormat.JSON,
            LogGroup = new LogGroup(this, name + "Logs", new LogGroupProps
            {
                Retention = RetentionDays.TWO_WEEKS,
                RemovalPolicy = RemovalPolicy.DESTROY,
            }),
        });

        if (!string.IsNullOrEmpty(props.AdotCollectorLayerArn))
        {
            function.AddLayers(LayerVersion.FromLayerVersionArn(this, name + "AdotLayer", props.AdotCollectorLayerArn));
            function.AddEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317");
        }

        return function;
    }

    private void AddAlarms(Queue queue, Queue deadLetters, Function processor, string? alarmEmail)
    {
        var topic = new Topic(this, "AlarmTopic");
        if (!string.IsNullOrEmpty(alarmEmail))
        {
            topic.AddSubscription(new EmailSubscription(alarmEmail));
        }

        var action = new SnsAction(topic);

        // Any message in the DLQ means an order needs a person.
        new Alarm(this, "DeadLetterQueueNotEmpty", new AlarmProps
        {
            Metric = deadLetters.MetricApproximateNumberOfMessagesVisible(new MetricOptions { Period = Duration.Minutes(1), Statistic = "Maximum" }),
            Threshold = 0,
            ComparisonOperator = ComparisonOperator.GREATER_THAN_THRESHOLD,
            EvaluationPeriods = 1,
            TreatMissingData = TreatMissingData.NOT_BREACHING,
            AlarmDescription = "Orders failed processing and were moved to the dead-letter queue.",
        }).AddAlarmAction(action);

        // Orders are waiting too long: processing is failing or cannot keep up.
        new Alarm(this, "OrdersBacklogAge", new AlarmProps
        {
            Metric = queue.MetricApproximateAgeOfOldestMessage(new MetricOptions { Period = Duration.Minutes(1), Statistic = "Maximum" }),
            Threshold = 300,
            ComparisonOperator = ComparisonOperator.GREATER_THAN_THRESHOLD,
            EvaluationPeriods = 5,
            TreatMissingData = TreatMissingData.NOT_BREACHING,
            AlarmDescription = "The oldest order in the queue has waited more than 5 minutes.",
        }).AddAlarmAction(action);

        new Alarm(this, "ProcessorErrors", new AlarmProps
        {
            Metric = processor.MetricErrors(new MetricOptions { Period = Duration.Minutes(5), Statistic = "Sum" }),
            Threshold = 0,
            ComparisonOperator = ComparisonOperator.GREATER_THAN_THRESHOLD,
            EvaluationPeriods = 1,
            TreatMissingData = TreatMissingData.NOT_BREACHING,
            AlarmDescription = "The processor Lambda itself failed (not individual messages).",
        }).AddAlarmAction(action);
    }
}

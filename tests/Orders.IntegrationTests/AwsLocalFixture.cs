using System.Net;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Orders.Infrastructure;

[assembly: AssemblyFixture(typeof(Orders.IntegrationTests.AwsLocalFixture))]

namespace Orders.IntegrationTests;

/// <summary>
/// DynamoDB Local and ElasticMQ in Docker, shared by all tests. Each test creates its own table names and
/// queues through <see cref="CreateEnvironmentAsync"/>, so tests never see each other's data.
/// </summary>
public sealed class AwsLocalFixture : IAsyncLifetime
{
    private static readonly BasicAWSCredentials Credentials = new("local", "local");

    private readonly IContainer dynamoContainer = new ContainerBuilder("amazon/dynamodb-local:latest")
        .WithCommand("-jar", "DynamoDBLocal.jar", "-inMemory", "-sharedDb")
        .WithPortBinding(8000, true)
        // DynamoDB Local answers a plain GET with 400 once it is ready.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(8000).ForStatusCode(HttpStatusCode.BadRequest)))
        .Build();

    private readonly IContainer sqsContainer = new ContainerBuilder("softwaremill/elasticmq-native:latest")
        .WithPortBinding(9324, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("started in"))
        .Build();

    public IAmazonDynamoDB Dynamo { get; private set; } = null!;

    public IAmazonSQS Sqs { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(dynamoContainer.StartAsync(), sqsContainer.StartAsync());

        Dynamo = new AmazonDynamoDBClient(Credentials, new AmazonDynamoDBConfig
        {
            ServiceURL = $"http://{dynamoContainer.Hostname}:{dynamoContainer.GetMappedPublicPort(8000)}",
            AuthenticationRegion = "eu-west-2",
        });
        Sqs = new AmazonSQSClient(Credentials, new AmazonSQSConfig
        {
            ServiceURL = $"http://{sqsContainer.Hostname}:{sqsContainer.GetMappedPublicPort(9324)}",
            AuthenticationRegion = "eu-west-2",
        });
    }

    /// <summary>Fresh tables and queues, plus a service provider wired to them the way the Lambda is.</summary>
    public async Task<TestEnvironment> CreateEnvironmentAsync(int maxReceiveCount = 5, int visibilityTimeoutSeconds = 30, IDictionary<string, string?>? settings = null)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var table = $"orders-{suffix}";
        var paymentsTable = $"payments-{suffix}";
        await CreateTableAsync(table);
        await CreateTableAsync(paymentsTable);

        var deadLetterUrl = (await Sqs.CreateQueueAsync($"orders-dlq-{suffix}")).QueueUrl;
        var deadLetterArn = (await Sqs.GetQueueAttributesAsync(deadLetterUrl, ["QueueArn"])).Attributes["QueueArn"];
        var queueUrl = (await Sqs.CreateQueueAsync(new CreateQueueRequest
        {
            QueueName = $"orders-{suffix}",
            Attributes = new()
            {
                ["VisibilityTimeout"] = visibilityTimeoutSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{deadLetterArn}}","maxReceiveCount":"{{maxReceiveCount}}"}""",
            },
        })).QueueUrl;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orders:TableName"] = table,
                ["Orders:PaymentsTableName"] = paymentsTable,
                ["Orders:QueueUrl"] = queueUrl,
                ["PaymentResilience:RetryBaseDelayMilliseconds"] = "1",
            })
            .AddInMemoryCollection(settings ?? new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection()
            .AddLogging()
            .AddOrdersResources(configuration)
            .AddOrderProcessing(configuration);
        // Point the real code at the containers instead of AWS.
        services.AddSingleton(Dynamo);
        services.AddSingleton(Sqs);

        return new TestEnvironment(services.BuildServiceProvider(), queueUrl, deadLetterUrl, paymentsTable);
    }

    public async ValueTask DisposeAsync()
    {
        Dynamo?.Dispose();
        Sqs?.Dispose();
        await dynamoContainer.DisposeAsync();
        await sqsContainer.DisposeAsync();
    }

    private async Task CreateTableAsync(string name) =>
        await Dynamo.CreateTableAsync(new CreateTableRequest
        {
            TableName = name,
            AttributeDefinitions = [new AttributeDefinition("pk", ScalarAttributeType.S)],
            KeySchema = [new KeySchemaElement("pk", KeyType.HASH)],
            BillingMode = BillingMode.PAY_PER_REQUEST,
        });
}

public sealed record TestEnvironment(ServiceProvider Services, string QueueUrl, string DeadLetterQueueUrl, string PaymentsTable);

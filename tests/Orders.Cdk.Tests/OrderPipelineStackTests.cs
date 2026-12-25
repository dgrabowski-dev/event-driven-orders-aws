using System.Text.Json;
using Amazon.CDK;
using Amazon.CDK.Assertions;
using Amazon.CDK.AWS.Lambda;

namespace Orders.Cdk.Tests;

/// <summary>
/// Checks the settings the reliability design depends on, so a later edit to the stack cannot quietly
/// break them.
/// </summary>
public sealed class OrderPipelineStackTests
{
    private static readonly Lazy<(Template Template, JsonElement Json)> Synthesised = new(Synthesise);

    private static Template Template => Synthesised.Value.Template;

    private static (Template, JsonElement) Synthesise()
    {
        var assetDirectory = Directory.CreateTempSubdirectory("orders-cdk-test").FullName;
        File.WriteAllText(Path.Combine(assetDirectory, "placeholder.txt"), "test asset");

        var app = new App();
        var stack = new OrderPipelineStack(app, "Test", new OrderPipelineStackProps
        {
            ApiCode = Code.FromAsset(assetDirectory),
            ProcessorCode = Code.FromAsset(assetDirectory),
        });
        var template = Template.FromStack(stack);
        return (template, JsonSerializer.SerializeToElement(template.ToJSON()));
    }

    [Fact]
    public void Timings_keep_redelivery_after_the_lease_and_the_lease_beyond_an_invocation()
    {
        var invocation = OrderPipelineStack.ProcessorTimeout.ToSeconds();
        var visibility = OrderPipelineStack.QueueVisibilityTimeout.ToSeconds();

        Assert.True(OrderPipelineStack.LeaseSeconds > invocation, "A live processor must never lose its lease.");
        Assert.True(visibility > OrderPipelineStack.LeaseSeconds, "A redelivered message must find the lease expired.");
        Assert.True(visibility >= 6 * invocation, "AWS recommends a visibility timeout of at least 6x the function timeout.");
    }

    [Fact]
    public void Main_queue_moves_failing_messages_to_the_dead_letter_queue()
    {
        Template.HasResourceProperties("AWS::SQS::Queue", new Dictionary<string, object>
        {
            ["VisibilityTimeout"] = 180,
            ["RedrivePolicy"] = Match.ObjectLike(new Dictionary<string, object> { ["maxReceiveCount"] = OrderPipelineStack.MaxReceiveCount }),
        });
    }

    [Fact]
    public void Both_queues_are_encrypted()
    {
        Template.ResourcePropertiesCountIs(
            "AWS::SQS::Queue",
            Match.ObjectLike(new Dictionary<string, object> { ["SqsManagedSseEnabled"] = true }),
            2);
    }

    [Fact]
    public void Processor_reports_partial_batch_failures()
    {
        Template.HasResourceProperties("AWS::Lambda::EventSourceMapping", new Dictionary<string, object>
        {
            ["FunctionResponseTypes"] = new[] { "ReportBatchItemFailures" },
            ["BatchSize"] = 10,
            ["ScalingConfig"] = new Dictionary<string, object> { ["MaximumConcurrency"] = 5 },
        });
    }

    [Fact]
    public void Functions_run_on_dotnet10_arm64_with_json_logs()
    {
        Template.ResourcePropertiesCountIs(
            "AWS::Lambda::Function",
            Match.ObjectLike(new Dictionary<string, object>
            {
                ["Runtime"] = "dotnet10",
                ["Architectures"] = new[] { "arm64" },
                ["LoggingConfig"] = Match.ObjectLike(new Dictionary<string, object> { ["LogFormat"] = "JSON" }),
            }),
            2);
    }

    [Fact]
    public void Api_function_can_send_and_read_but_not_write_orders()
    {
        var actions = PolicyActionsForRole("ApiFunctionServiceRole");

        Assert.Contains("sqs:SendMessage", actions);
        Assert.Contains("dynamodb:GetItem", actions);
        Assert.DoesNotContain(actions, a => a is "dynamodb:PutItem" or "dynamodb:UpdateItem" or "dynamodb:DeleteItem" or "dynamodb:BatchWriteItem");
    }

    [Fact]
    public void Processor_can_write_orders_but_cannot_send_messages()
    {
        var actions = PolicyActionsForRole("ProcessorFunctionServiceRole");

        Assert.Contains("dynamodb:UpdateItem", actions);
        Assert.DoesNotContain("sqs:SendMessage", actions);
    }

    [Fact]
    public void Alarms_cover_the_dead_letter_queue_backlog_age_and_function_errors()
    {
        Template.ResourceCountIs("AWS::CloudWatch::Alarm", 3);
        Template.HasResourceProperties("AWS::CloudWatch::Alarm", new Dictionary<string, object>
        {
            ["MetricName"] = "ApproximateNumberOfMessagesVisible",
            ["Threshold"] = 0,
            ["ComparisonOperator"] = "GreaterThanThreshold",
        });
    }

    [Fact]
    public void Http_api_is_throttled()
    {
        Template.HasResourceProperties("AWS::ApiGatewayV2::Stage", new Dictionary<string, object>
        {
            ["StageName"] = "$default",
            ["DefaultRouteSettings"] = Match.ObjectLike(new Dictionary<string, object> { ["ThrottlingRateLimit"] = 50 }),
        });
    }

    /// <summary>Every IAM action granted by inline policies attached to the role whose logical id starts with the prefix.</summary>
    private static List<string> PolicyActionsForRole(string roleLogicalIdPrefix)
    {
        var actions = new List<string>();
        foreach (var resource in Synthesised.Value.Json.GetProperty("Resources").EnumerateObject())
        {
            if (resource.Value.GetProperty("Type").GetString() != "AWS::IAM::Policy")
            {
                continue;
            }

            var properties = resource.Value.GetProperty("Properties");
            var attached = properties.GetProperty("Roles").EnumerateArray()
                .Any(r => r.TryGetProperty("Ref", out var reference) && reference.GetString()!.StartsWith(roleLogicalIdPrefix, StringComparison.Ordinal));
            if (!attached)
            {
                continue;
            }

            foreach (var statement in properties.GetProperty("PolicyDocument").GetProperty("Statement").EnumerateArray())
            {
                var action = statement.GetProperty("Action");
                actions.AddRange(action.ValueKind == JsonValueKind.Array ? action.EnumerateArray().Select(a => a.GetString()!) : [action.GetString()!]);
            }
        }

        Assert.NotEmpty(actions);
        return actions;
    }
}

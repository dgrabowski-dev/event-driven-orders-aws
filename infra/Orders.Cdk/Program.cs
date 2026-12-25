using Amazon.CDK;
using Amazon.CDK.AWS.Lambda;
using Orders.Cdk;

var app = new App();

// Lambda packages are built by scripts/publish-lambdas.sh before `cdk deploy`.
_ = new OrderPipelineStack(app, "OrderPipeline", new OrderPipelineStackProps
{
    ApiCode = Code.FromAsset("artifacts/lambda/api"),
    ProcessorCode = Code.FromAsset("artifacts/lambda/processor"),
    AlarmEmail = app.Node.TryGetContext("alarmEmail") as string,
    AdotCollectorLayerArn = app.Node.TryGetContext("adotCollectorLayerArn") as string,
    Description = "Event-driven order processing sample: API Gateway, Lambda, SQS and DynamoDB",
});

app.Synth();

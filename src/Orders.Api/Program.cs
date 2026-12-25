using OpenTelemetry.Trace;
using Orders.Api;
using Orders.Infrastructure;
using Orders.Infrastructure.Sqs;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.AddAWSLambdaHosting(LambdaEventSource.HttpApi);
builder.Logging.ClearProviders().AddJsonConsole(o => o.IncludeScopes = true);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    foreach (var converter in OrdersJson.Options.Converters)
    {
        o.SerializerOptions.Converters.Add(converter);
    }
});
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOrdersResources(builder.Configuration);
builder.Services.AddOrdersTelemetry("orders-api", tracing => tracing.AddAspNetCoreInstrumentation());

var app = builder.Build();

app.UseExceptionHandler();
app.MapOrderEndpoints();
app.MapGet("/health", () => Results.Ok(new { status = "Healthy" }));

await app.RunAsync();

/// <summary>Exposed for WebApplicationFactory in the tests.</summary>
public partial class Program;

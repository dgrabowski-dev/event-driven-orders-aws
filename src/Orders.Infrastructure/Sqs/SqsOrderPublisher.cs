using System.Diagnostics;
using System.Text.Json;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Options;
using Orders.Core.Messaging;
using Orders.Infrastructure.Telemetry;

namespace Orders.Infrastructure.Sqs;

internal sealed class SqsOrderPublisher(IAmazonSQS sqs, IOptions<OrdersResourceOptions> options) : IOrderPublisher
{
    public async Task PublishAsync(OrderPlacedMessage message, CancellationToken cancellationToken)
    {
        using var activity = OrdersTelemetry.ActivitySource.StartActivity("orders publish", ActivityKind.Producer);
        activity?.SetTag("messaging.system", "aws_sqs");
        activity?.SetTag("messaging.operation.type", "publish");
        activity?.SetTag("order.id", message.OrderId);

        var request = new SendMessageRequest
        {
            QueueUrl = options.Value.QueueUrl,
            MessageBody = JsonSerializer.Serialize(message, OrdersJson.Options),
            MessageAttributes = [],
        };
        // Carry the trace across the queue, so the processor's work joins the API request's trace.
        TraceContextPropagation.Inject(Activity.Current, request.MessageAttributes);

        await sqs.SendMessageAsync(request, cancellationToken);
    }
}

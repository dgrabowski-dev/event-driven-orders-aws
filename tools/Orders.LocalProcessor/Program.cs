using Amazon.Lambda.SQSEvents;
using Amazon.Lambda.TestUtilities;
using Amazon.SQS;
using Amazon.SQS.Model;
using Orders.Processor;

// Does what Lambda's SQS trigger does: long-poll the queue, hand batches to the same ProcessorFunction the
// Lambda runs, and delete only the messages the function did not report as failed.
// Failed messages reappear after the visibility timeout, and ElasticMQ moves them to the
// dead-letter queue after the maximum receive count, as SQS does.

var queueUrl = Environment.GetEnvironmentVariable("Orders__QueueUrl")
    ?? throw new InvalidOperationException("Set Orders__QueueUrl (see Properties/launchSettings.json).");

using var sqs = new AmazonSQSClient();
var function = new ProcessorFunction();
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

Console.WriteLine($"Polling {queueUrl}. Press Ctrl+C to stop.");

while (!stop.IsCancellationRequested)
{
    ReceiveMessageResponse received;
    try
    {
        received = await sqs.ReceiveMessageAsync(
            new ReceiveMessageRequest
            {
                QueueUrl = queueUrl,
                MaxNumberOfMessages = 10,
                WaitTimeSeconds = 10,
                MessageAttributeNames = ["All"],
                MessageSystemAttributeNames = ["All"],
            },
            stop.Token);
    }
    catch (OperationCanceledException)
    {
        break;
    }

    if (received.Messages is not { Count: > 0 } messages)
    {
        continue;
    }

    var sqsEvent = new SQSEvent
    {
        Records = messages.Select(m => new SQSEvent.SQSMessage
        {
            MessageId = m.MessageId,
            ReceiptHandle = m.ReceiptHandle,
            Body = m.Body,
            Attributes = m.Attributes ?? [],
            MessageAttributes = (m.MessageAttributes ?? []).ToDictionary(
                a => a.Key,
                a => new SQSEvent.MessageAttribute { DataType = a.Value.DataType, StringValue = a.Value.StringValue }),
        }).ToList(),
    };

    var response = await function.FunctionHandler(sqsEvent, new TestLambdaContext { RemainingTime = TimeSpan.FromSeconds(30) });
    var failed = response.BatchItemFailures.Select(f => f.ItemIdentifier).ToHashSet();

    foreach (var message in messages.Where(m => !failed.Contains(m.MessageId)))
    {
        await sqs.DeleteMessageAsync(queueUrl, message.ReceiptHandle);
    }

    Console.WriteLine($"Batch of {messages.Count}: {messages.Count - failed.Count} done, {failed.Count} left for retry.");
}

using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Orders.Infrastructure.Telemetry;

public static class OrdersTelemetry
{
    public const string Name = "Orders";

    public static readonly ActivitySource ActivitySource = new(Name);

    private static readonly Meter Meter = new(Name);

    /// <summary>Messages processed, tagged with the outcome (Confirmed, Duplicate, Conflict...).</summary>
    public static readonly Counter<long> MessagesProcessed = Meter.CreateCounter<long>("orders.messages.processed");

    /// <summary>Messages that failed and were left on the queue for redelivery.</summary>
    public static readonly Counter<long> MessagesFailed = Meter.CreateCounter<long>("orders.messages.failed");
}

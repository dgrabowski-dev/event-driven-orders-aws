using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using SqsAttribute = Amazon.SQS.Model.MessageAttributeValue;

namespace Orders.Infrastructure.Telemetry;

/// <summary>
/// Writes and reads W3C trace context (traceparent, tracestate) in SQS message attributes.
/// Uses the W3C propagator directly rather than the global default, so it behaves the same in tests.
/// </summary>
public static class TraceContextPropagation
{
    private static readonly TraceContextPropagator Propagator = new();

    public static void Inject(Activity? activity, Dictionary<string, SqsAttribute> attributes)
    {
        if (activity is null)
        {
            return;
        }

        Propagator.Inject(
            new PropagationContext(activity.Context, Baggage.Current),
            attributes,
            static (carrier, key, value) => carrier[key] = new SqsAttribute { DataType = "String", StringValue = value });
    }

    /// <summary>Reads trace context from attributes given as name and string value.</summary>
    public static ActivityContext Extract(IReadOnlyDictionary<string, string> attributes)
    {
        var context = Propagator.Extract(
            default,
            attributes,
            static (carrier, key) => carrier.TryGetValue(key, out var value) ? [value] : []);
        return context.ActivityContext;
    }
}

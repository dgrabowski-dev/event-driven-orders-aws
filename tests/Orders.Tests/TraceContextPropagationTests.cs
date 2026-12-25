using System.Diagnostics;
using Orders.Infrastructure.Telemetry;
using SqsAttribute = Amazon.SQS.Model.MessageAttributeValue;

namespace Orders.Tests;

public sealed class TraceContextPropagationTests
{
    [Fact]
    public void Trace_context_survives_a_round_trip_through_message_attributes()
    {
        using var activity = new Activity("publish").SetIdFormat(ActivityIdFormat.W3C).Start();
        var attributes = new Dictionary<string, SqsAttribute>();

        TraceContextPropagation.Inject(activity, attributes);
        var extracted = TraceContextPropagation.Extract(attributes.ToDictionary(a => a.Key, a => a.Value.StringValue));

        Assert.Equal("String", attributes["traceparent"].DataType);
        Assert.Equal(activity.TraceId, extracted.TraceId);
        Assert.Equal(activity.SpanId, extracted.SpanId);
    }

    [Fact]
    public void No_activity_means_no_attributes()
    {
        var attributes = new Dictionary<string, SqsAttribute>();

        TraceContextPropagation.Inject(null, attributes);

        Assert.Empty(attributes);
    }

    [Fact]
    public void Missing_attributes_give_an_empty_context()
    {
        Assert.Equal(default, TraceContextPropagation.Extract(new Dictionary<string, string>()));
    }
}

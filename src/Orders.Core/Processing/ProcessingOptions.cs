using System.ComponentModel.DataAnnotations;

namespace Orders.Core.Processing;

public sealed class ProcessingOptions
{
    public const string Section = "Processing";

    /// <summary>
    /// How long a processor owns an order. Must be longer than one Lambda invocation and shorter than the
    /// queue's visibility timeout, so a redelivered message always finds the lease expired.
    /// </summary>
    [Range(1, 3600)]
    public int LeaseSeconds { get; set; } = 60;
}

/// <summary>Fault injection for experiments. Every rate is 0 unless configured.</summary>
public sealed class FaultInjectionOptions
{
    public const string Section = "FaultInjection";

    /// <summary>Chance that a payment call fails with a transient error.</summary>
    [Range(0.0, 1.0)]
    public double PaymentFaultRate { get; set; }

    /// <summary>Chance that a payment call is delayed by <see cref="PaymentLatencyMilliseconds"/>.</summary>
    [Range(0.0, 1.0)]
    public double PaymentLatencyRate { get; set; }

    [Range(0, 60_000)]
    public int PaymentLatencyMilliseconds { get; set; } = 5_000;

    /// <summary>Chance that the processor crashes after taking payment but before recording it: the worst moment.</summary>
    [Range(0.0, 1.0)]
    public double CrashAfterPaymentRate { get; set; }
}

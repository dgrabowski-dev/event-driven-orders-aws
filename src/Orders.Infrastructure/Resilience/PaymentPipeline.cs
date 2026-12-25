using Orders.Core.Payments;
using Orders.Core.Processing;
using Polly;
using Polly.CircuitBreaker;
using Polly.Retry;
using Polly.Simmy;
using Polly.Timeout;

namespace Orders.Infrastructure.Resilience;

/// <summary>
/// Retry, circuit breaker and per-attempt timeout around the payment provider, with optional injected
/// faults inside them so the outer strategies can be seen handling them.
/// </summary>
public static class PaymentPipeline
{
    public const string Name = "payments";

    public static void Configure(ResiliencePipelineBuilder builder, PaymentResilienceOptions resilience, FaultInjectionOptions faults)
    {
        var transient = new PredicateBuilder()
            .Handle<PaymentGatewayUnavailableException>()
            .Handle<TimeoutRejectedException>();

        // Outermost: retry a few times quickly. Longer outages are left to SQS redelivery, which retries
        // the whole message later without holding a Lambda invocation open.
        builder.AddRetry(new RetryStrategyOptions
        {
            ShouldHandle = transient,
            MaxRetryAttempts = resilience.MaxRetryAttempts,
            Delay = TimeSpan.FromMilliseconds(resilience.RetryBaseDelayMilliseconds),
            BackoffType = DelayBackoffType.Exponential,
            UseJitter = true,
        });

        // Stop calling a provider that is clearly down. BrokenCircuitException is not retried above;
        // the message goes back to the queue instead.
        builder.AddCircuitBreaker(new CircuitBreakerStrategyOptions
        {
            ShouldHandle = transient,
            FailureRatio = 0.5,
            MinimumThroughput = 10,
            SamplingDuration = TimeSpan.FromSeconds(30),
            BreakDuration = TimeSpan.FromSeconds(15),
        });

        builder.AddTimeout(TimeSpan.FromMilliseconds(resilience.AttemptTimeoutMilliseconds));

        // Innermost: injected faults, as if they came from the provider. Disabled when the rates are 0.
        builder.AddChaosLatency(faults.PaymentLatencyRate, TimeSpan.FromMilliseconds(faults.PaymentLatencyMilliseconds));
        builder.AddChaosFault(faults.PaymentFaultRate, () => new PaymentGatewayUnavailableException("Injected payment fault."));
    }
}

public sealed class PaymentResilienceOptions
{
    public const string Section = "PaymentResilience";

    public int MaxRetryAttempts { get; set; } = 3;

    public int RetryBaseDelayMilliseconds { get; set; } = 200;

    public int AttemptTimeoutMilliseconds { get; set; } = 2_000;
}

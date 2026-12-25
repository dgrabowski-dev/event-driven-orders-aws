using Orders.Core.Payments;
using Orders.Core.Processing;
using Orders.Infrastructure.Resilience;
using Polly;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace Orders.Tests;

/// <summary>The real resilience pipeline, with fast timings and injected faults.</summary>
public sealed class PaymentPipelineTests
{
    private static readonly PaymentResilienceOptions Fast = new() { MaxRetryAttempts = 3, RetryBaseDelayMilliseconds = 1, AttemptTimeoutMilliseconds = 100 };
    private static readonly PaymentResult Approved = new("pay_1", true, null);

    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private static ResiliencePipeline Build(FaultInjectionOptions? faults = null)
    {
        var builder = new ResiliencePipelineBuilder();
        PaymentPipeline.Configure(builder, Fast, faults ?? new FaultInjectionOptions());
        return builder.Build();
    }

    [Fact]
    public async Task Transient_failures_are_retried_until_the_call_succeeds()
    {
        var calls = 0;

        var result = await Build().ExecuteAsync(_ =>
        {
            calls++;
            return calls < 3 ? throw new PaymentGatewayUnavailableException() : ValueTask.FromResult(Approved);
        }, ct);

        Assert.Equal(Approved, result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Persistent_injected_faults_fail_after_the_retries_without_reaching_the_provider()
    {
        var calls = 0;
        var pipeline = Build(new FaultInjectionOptions { PaymentFaultRate = 1.0 });

        await Assert.ThrowsAsync<PaymentGatewayUnavailableException>(async () =>
            await pipeline.ExecuteAsync(_ =>
            {
                calls++;
                return ValueTask.FromResult(Approved);
            }, ct));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Injected_latency_is_cut_off_by_the_per_attempt_timeout()
    {
        var pipeline = Build(new FaultInjectionOptions { PaymentLatencyRate = 1.0, PaymentLatencyMilliseconds = 5_000 });
        var started = TimeProvider.System.GetTimestamp();

        await Assert.ThrowsAsync<TimeoutRejectedException>(async () =>
            await pipeline.ExecuteAsync(_ => ValueTask.FromResult(Approved), ct));

        // Four attempts of about 100 ms, far below the 5 s injected delay.
        Assert.True(TimeProvider.System.GetElapsedTime(started) < TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Circuit_opens_after_repeated_failures_and_then_fails_fast()
    {
        var pipeline = Build();
        var calls = 0;
        Exception? last = null;

        for (var i = 0; i < 10 && last is not BrokenCircuitException; i++)
        {
            last = await Record.ExceptionAsync(async () =>
                await pipeline.ExecuteAsync<PaymentResult>(_ =>
                {
                    calls++;
                    throw new PaymentGatewayUnavailableException();
                }, ct));
        }

        Assert.IsType<BrokenCircuitException>(last);
        var callsWhenOpen = calls;

        await Assert.ThrowsAsync<BrokenCircuitException>(async () =>
            await pipeline.ExecuteAsync(_ =>
            {
                calls++;
                return ValueTask.FromResult(Approved);
            }, ct));
        Assert.Equal(callsWhenOpen, calls);
    }
}

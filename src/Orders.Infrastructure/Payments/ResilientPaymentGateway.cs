using Orders.Core.Payments;
using Polly;
using Polly.Registry;

namespace Orders.Infrastructure.Payments;

/// <summary>Runs every payment call through the resilience pipeline.</summary>
internal sealed class ResilientPaymentGateway(SimulatedPaymentGateway inner, ResiliencePipelineProvider<string> pipelines) : IPaymentGateway
{
    private readonly ResiliencePipeline pipeline = pipelines.GetPipeline(Resilience.PaymentPipeline.Name);

    public async Task<PaymentResult> ChargeAsync(ChargeRequest request, CancellationToken cancellationToken) =>
        await pipeline.ExecuteAsync(
            static async (state, ct) => await state.inner.ChargeAsync(state.request, ct),
            (inner, request),
            cancellationToken);
}

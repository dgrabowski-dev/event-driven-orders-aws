using Microsoft.AspNetCore.Mvc;
using Orders.Core.Messaging;
using Orders.Core.Orders;
using Orders.Core.Processing;

namespace Orders.Api;

public static class OrderEndpoints
{
    public static void MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        var orders = app.MapGroup("/orders");

        // Accepts the order and queues it. Payment happens asynchronously in the processor.
        orders.MapPost("/", async (
            [FromBody] PlaceOrderRequest request,
            [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            IOrderPublisher publisher,
            TimeProvider clock,
            CancellationToken cancellationToken) =>
        {
            var result = OrderFactory.Create(request, idempotencyKey, clock);
            if (!result.Succeeded)
            {
                return Results.ValidationProblem(result.Errors);
            }

            var message = result.Message!;
            await publisher.PublishAsync(message, cancellationToken);

            // The same Idempotency-Key always produces the same order id, so a retried request gets the same answer.
            return Results.Accepted($"/orders/{message.OrderId}", new OrderAccepted(message.OrderId, message.TotalPence));
        });

        orders.MapGet("/{orderId}", async (string orderId, IOrderRepository repository, CancellationToken cancellationToken) =>
        {
            if (!OrderId.IsValid(orderId))
            {
                return Results.NotFound();
            }

            var order = await repository.GetAsync(orderId, cancellationToken);
            return order is null
                ? Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Order not found",
                    detail: "Accepted orders appear here once the processor picks them up, usually within seconds.")
                : Results.Ok(order);
        });
    }
}

public sealed record OrderAccepted(string OrderId, int TotalPence)
{
    public string Status => "Accepted";
}

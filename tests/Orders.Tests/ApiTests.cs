using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Orders.Core.Messaging;
using Orders.Core.Payments;
using Orders.Core.Processing;

namespace Orders.Tests;

/// <summary>The HTTP API, hosted in memory with the queue and table replaced by fakes.</summary>
public sealed class ApiTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly RecordingPublisher publisher = new();
    private readonly InMemoryOrderRepository repository = new();
    private readonly HttpClient client;
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public ApiTests(WebApplicationFactory<Program> factory) =>
        client = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IOrderPublisher>(publisher);
            services.AddSingleton<IOrderRepository>(repository);
        })).CreateClient();

    [Fact]
    public async Task Valid_order_is_accepted_and_queued_with_catalog_prices()
    {
        // The client tries to set its own price. It is ignored.
        using var request = Post("key-1", """{"customerId":"cust-1","lines":[{"sku":"BEANS-HOUSE-250G","quantity":2,"unitPricePence":1}]}""");

        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        var orderId = body.GetProperty("orderId").GetString();
        Assert.Equal($"/orders/{orderId}", response.Headers.Location!.ToString());
        Assert.Equal(1700, body.GetProperty("totalPence").GetInt32());
        Assert.Equal(1700, Assert.Single(publisher.Published).TotalPence);
    }

    [Fact]
    public async Task Retrying_with_the_same_key_returns_the_same_order_id()
    {
        const string json = """{"customerId":"cust-1","lines":[{"sku":"GRINDER-HAND","quantity":1}]}""";

        using var first = Post("retry-key", json);
        using var second = Post("retry-key", json);
        var a = await (await client.SendAsync(first, ct)).Content.ReadFromJsonAsync<JsonElement>(ct);
        var b = await (await client.SendAsync(second, ct)).Content.ReadFromJsonAsync<JsonElement>(ct);

        Assert.Equal(a.GetProperty("orderId").GetString(), b.GetProperty("orderId").GetString());
    }

    [Fact]
    public async Task Missing_idempotency_key_is_a_validation_error()
    {
        using var request = Post(null, """{"customerId":"cust-1","lines":[{"sku":"GRINDER-HAND","quantity":1}]}""");

        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        Assert.True(problem.GetProperty("errors").TryGetProperty("Idempotency-Key", out _));
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Unknown_product_is_a_validation_error()
    {
        using var request = Post("key-2", """{"customerId":"cust-1","lines":[{"sku":"TEAPOT","quantity":1}]}""");

        var response = await client.SendAsync(request, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Processed_order_can_be_read_back()
    {
        var message = TestOrders.Message(key: "read-back");
        var now = message.PlacedAt;
        await repository.TryClaimAsync(message, now, now.AddMinutes(1), ct);
        await repository.TryCompleteAsync(message.OrderId, 1, Core.Orders.OrderStatus.Confirmed, new PaymentResult("pay_9", true, null), now, ct);

        var order = await client.GetFromJsonAsync<JsonElement>($"/orders/{message.OrderId}", ct);

        Assert.Equal("Confirmed", order.GetProperty("status").GetString());
        Assert.Equal("pay_9", order.GetProperty("paymentId").GetString());
    }

    [Fact]
    public async Task Unknown_or_malformed_order_ids_are_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/orders/ord_000000000000000000000000", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/orders/not-an-id", ct)).StatusCode);
    }

    private static HttpRequestMessage Post(string? idempotencyKey, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/orders/") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        if (idempotencyKey is not null)
        {
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        }

        return request;
    }
}

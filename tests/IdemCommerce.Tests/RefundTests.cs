using System.Net;
using IdemCommerce.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Tests;

[Collection(ApiCollection.Name)]
public sealed class RefundTests(ApiFixture fx)
{
    [Fact]
    public async Task Refund_OfPaidOrder_Returns201_AndWritesOutboxEvent()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant, 100m);

        using var response = await Http.RefundAsync(client, tenant, Http.NewKey(), orderId, 40m);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var refundId = await Http.IdAsync(response, "refundId");
        var events = await fx.QueryAsync(db => db.Set<IdemPipeline.Outbox.OutboxMessage>().AsNoTracking()
            .Where(m => m.AggregateType == "Refund" && m.AggregateId == refundId.ToString()).ToListAsync());
        Assert.Equal("RefundCreated", Assert.Single(events).EventType);
    }

    [Fact]
    public async Task Refund_SameKeyTwice_ReplaysAndRefundsOnce()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant);

        using var first = await Http.RefundAsync(client, tenant, key, orderId, 10m);
        using var second = await Http.RefundAsync(client, tenant, key, orderId, 10m);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Refunds.CountAsync(r => r.OrderId == orderId)));
    }

    [Fact]
    public async Task Refund_OrderWithoutPayment_Returns422()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);

        using var response = await Http.RefundAsync(client, tenant, Http.NewKey(), orderId, 5m);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Refund_UnknownOrAnotherTenantsOrder_Returns404()
    {
        using var client = fx.CreateClient();
        var someoneElses = await Http.PaidOrderAsync(client, Http.NewTenant());

        using var unknown = await Http.RefundAsync(client, Http.NewTenant(), Http.NewKey(), Guid.NewGuid(), 5m);
        using var foreign = await Http.RefundAsync(client, Http.NewTenant(), Http.NewKey(), someoneElses, 5m);

        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task Refund_AboveThePaymentAmount_Returns422_AndStoresNothing()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant, 50m);

        using var response = await Http.RefundAsync(client, tenant, Http.NewKey(), orderId, 50.01m);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal(0, await fx.QueryAsync(db => db.Refunds.CountAsync(r => r.OrderId == orderId)));
    }

    [Fact]
    public async Task Refund_CurrencyMismatch_Returns422()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant, 50m, "USD");

        using var response = await Http.RefundAsync(client, tenant, Http.NewKey(), orderId, 5m, "EUR");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    [Fact]
    public async Task Refund_InvalidBody_Returns400()
    {
        using var client = fx.CreateClient();
        using var response = await Http.PostAsync(client, "/api/refunds", Http.NewTenant(), Http.NewKey(),
            new { orderId = Guid.Empty, amount = 0, currency = "x" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}

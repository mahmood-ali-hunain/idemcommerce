using System.Net;
using IdemCommerce.Tests.Infrastructure;
using IdemPipeline.Idempotency;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Tests;

[Collection(ApiCollection.Name)]
public sealed class PaymentTests(ApiFixture fx)
{
    private static Task<HttpResponseMessage> ResolveAsync(HttpClient c, string tenant, string key, string resolution) =>
        Http.PostAsync(c, $"/api/idempotency/{key}/resolve", tenant, $"resolve-{key}", new { resolution });

    [Fact]
    public async Task Pay_Returns201_MarksOrderPaid_AndWritesPaymentCaptured()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant, 80m);

        using var response = await Http.PayAsync(client, tenant, Http.NewKey(), orderId);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var paymentId = await Http.IdAsync(response, "paymentId");
        Assert.Equal("Paid", (await fx.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId))).Status);
        var events = await fx.QueryAsync(db => db.Set<IdemPipeline.Outbox.OutboxMessage>().AsNoTracking()
            .Where(m => m.AggregateType == "Payment" && m.AggregateId == paymentId.ToString()).ToListAsync());
        Assert.Equal("PaymentCaptured", Assert.Single(events).EventType);
    }

    [Fact]
    public async Task Pay_SameKeyTwice_ReplaysAndChargesOnce()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);

        using var first = await Http.PayAsync(client, tenant, key, orderId);
        using var second = await Http.PayAsync(client, tenant, key, orderId);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Payments.CountAsync(p => p.OrderId == orderId)));
    }

    [Fact]
    public async Task Pay_UnknownOrder_Returns404()
    {
        using var client = fx.CreateClient();
        using var response = await Http.PayAsync(client, Http.NewTenant(), Http.NewKey(), Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Pay_AnotherTenantsOrder_Returns404()
    {
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, Http.NewTenant());

        using var response = await Http.PayAsync(client, Http.NewTenant(), Http.NewKey(), orderId);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Pay_AlreadyPaidOrder_WithNewKey_Returns409()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant);

        using var response = await Http.PayAsync(client, tenant, Http.NewKey(), orderId);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Payments.CountAsync(p => p.OrderId == orderId)));
    }

    [Fact]
    public async Task Pay_Uncertain_DiscardsLocalWrites_AndRetryIsBlockedWith409()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);

        using var first = await Http.PayAsync(client, tenant, key, orderId, uncertain: true);
        using var retry = await Http.PayAsync(client, tenant, key, orderId);

        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        // The endpoint's own writes were rolled back: no payment, order still unpaid, no PaymentCaptured event.
        Assert.Equal(0, await fx.QueryAsync(db => db.Payments.CountAsync(p => p.OrderId == orderId)));
        Assert.Equal("Created", (await fx.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId))).Status);
        var key1 = await fx.QueryAsync(db => db.Set<IdempotencyKey>().AsNoTracking().SingleAsync(k => k.TenantId == tenant && k.Key == key));
        Assert.Equal(IdempotencyStatus.Uncertain, key1.Status);
    }

    [Fact]
    public async Task Pay_Uncertain_ResolvedConfirmed_RetrySucceedsWithoutCreatingAPayment()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);
        using var first = await Http.PayAsync(client, tenant, key, orderId, uncertain: true);
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);

        using var resolve = await ResolveAsync(client, tenant, key, "confirmed");
        Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
        using var retry = await Http.PayAsync(client, tenant, key, orderId);

        // "Confirmed" = the provider did charge. The key is settled; the retry is answered from storage.
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("true", Assert.Single(retry.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(0, await fx.QueryAsync(db => db.Payments.CountAsync(p => p.OrderId == orderId)));
    }

    [Fact]
    public async Task Pay_Uncertain_ResolvedNotApplied_RetryChargesOnce()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);
        using var first = await Http.PayAsync(client, tenant, key, orderId, uncertain: true);
        Assert.Equal(HttpStatusCode.InternalServerError, first.StatusCode);

        using var resolve = await ResolveAsync(client, tenant, key, "not-applied");
        Assert.Equal(HttpStatusCode.OK, resolve.StatusCode);
        using var retry = await Http.PayAsync(client, tenant, key, orderId);

        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Payments.CountAsync(p => p.OrderId == orderId)));
        Assert.Equal("Paid", (await fx.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId))).Status);
    }

    [Fact]
    public async Task Resolve_KeyThatIsNotUncertain_Returns409_AndUnknownKeyReturns404()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        using var created = await Http.CreateOrderAsync(client, tenant, key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var completed = await ResolveAsync(client, tenant, key, "not-applied");
        using var unknown = await ResolveAsync(client, tenant, Http.NewKey(), "confirmed");

        Assert.Equal(HttpStatusCode.Conflict, completed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task Resolve_AnotherTenantsUncertainKey_Returns404()
    {
        var owner = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, owner);
        using var first = await Http.PayAsync(client, owner, key, orderId, uncertain: true);

        using var resolve = await ResolveAsync(client, Http.NewTenant(), key, "not-applied");

        Assert.Equal(HttpStatusCode.NotFound, resolve.StatusCode);
    }
}

using System.Net;
using IdemCommerce.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Tests;

[Collection(ApiCollection.Name)]
public sealed class OrderTests(ApiFixture fx)
{
    [Fact]
    public async Task CreateOrder_Returns201_AndWritesOrderAndOutboxEvent()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();

        using var response = await Http.CreateOrderAsync(client, tenant, Http.NewKey(), 125.50m, "EUR");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var orderId = await Http.IdAsync(response, "orderId");
        var order = await fx.QueryAsync(db => db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId));
        Assert.Equal(tenant, order.TenantId);
        Assert.Equal(125.50m, order.Amount);
        Assert.Equal("Created", order.Status);

        var outbox = await fx.QueryAsync(db => db.Set<IdemPipeline.Outbox.OutboxMessage>().AsNoTracking()
            .Where(m => m.AggregateType == "Order" && m.AggregateId == orderId.ToString()).ToListAsync());
        var message = Assert.Single(outbox);
        Assert.Equal("OrderCreated", message.EventType);
        Assert.Equal(1, message.SequenceNumber);
    }

    [Fact]
    public async Task CreateOrder_WithoutIdempotencyKey_Returns400()
    {
        using var client = fx.CreateClient();
        using var response = await Http.CreateOrderAsync(client, Http.NewTenant(), key: null!);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateOrder_WithoutTenantHeader_Returns400()
    {
        using var client = fx.CreateClient();
        using var response = await Http.PostAsync(client, "/api/orders", tenant: null, Http.NewKey(), new { customerId = "c", amount = 5m, currency = "USD" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData(0, "USD")]
    [InlineData(-5, "USD")]
    [InlineData(10, "usd")]
    [InlineData(10, null)]
    public async Task CreateOrder_InvalidBody_Returns400_AndNothingIsStored(double amount, string? currency)
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();

        using var response = await Http.PostAsync(client, "/api/orders", tenant, Http.NewKey(), new { customerId = "c", amount, currency });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, await fx.QueryAsync(db => db.Orders.CountAsync(o => o.TenantId == tenant)));
    }

    [Fact]
    public async Task SequentialDuplicate_ReturnsCachedResponse_WithoutASecondOrder()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();

        using var first = await Http.CreateOrderAsync(client, tenant, key);
        using var second = await Http.CreateOrderAsync(client, tenant, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", Assert.Single(second.Headers.GetValues("Idempotency-Replayed")));
        Assert.Equal(await Http.IdAsync(first, "orderId"), await Http.IdAsync(second, "orderId"));
        Assert.Equal(1, await fx.QueryAsync(db => db.Orders.CountAsync(o => o.TenantId == tenant)));
    }

    [Fact]
    public async Task SameKey_DifferentBody_Returns422()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();

        using var first = await Http.CreateOrderAsync(client, tenant, key, amount: 10m);
        using var second = await Http.CreateOrderAsync(client, tenant, key, amount: 99m);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, second.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Orders.CountAsync(o => o.TenantId == tenant)));
    }

    [Fact]
    public async Task TenConcurrentDuplicates_ProduceOneOrder_OneOutboxMessage_OneNotification()
    {
        var tenant = Http.NewTenant();
        var key = Http.NewKey();
        using var client = fx.CreateClient();

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            return await Http.CreateOrderAsync(client, tenant, key);
        })).ToArray();
        gate.SetResult();
        var responses = await Task.WhenAll(requests);

        // Losers see either the replayed 200 or a 409 "in progress"; never a second 201.
        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK, HttpStatusCode.Conflict }));

        var order = Assert.Single(await fx.QueryAsync(db => db.Orders.Where(o => o.TenantId == tenant).ToListAsync()));
        var outbox = await fx.QueryAsync(db => db.Set<IdemPipeline.Outbox.OutboxMessage>()
            .Where(m => m.AggregateType == "Order" && m.AggregateId == order.Id.ToString()).ToListAsync());
        Assert.Single(outbox);

        var notifications = await fx.WaitForAsync(
            db => db.Notifications.Where(n => n.OrderId == order.Id).ToListAsync(), n => n.Count >= 1);
        // Let any (wrong) extra delivery surface before asserting "exactly one".
        await Task.Delay(TimeSpan.FromSeconds(3));
        notifications = await fx.QueryAsync(db => db.Notifications.Where(n => n.OrderId == order.Id).ToListAsync());
        Assert.Single(notifications);

        foreach (var r in responses)
        {
            r.Dispose();
        }
    }

    [Fact]
    public async Task SameKey_InTwoTenants_CreatesTwoIndependentOrders()
    {
        var key = Http.NewKey();
        var (a, b) = (Http.NewTenant(), Http.NewTenant());
        using var client = fx.CreateClient();

        using var ra = await Http.CreateOrderAsync(client, a, key);
        using var rb = await Http.CreateOrderAsync(client, b, key);

        Assert.Equal(HttpStatusCode.Created, ra.StatusCode);
        Assert.Equal(HttpStatusCode.Created, rb.StatusCode);
        Assert.NotEqual(await Http.IdAsync(ra, "orderId"), await Http.IdAsync(rb, "orderId"));
    }

    [Fact]
    public async Task Tenants_CannotSeeEachOthersOrdersOrNotifications()
    {
        var (a, b) = (Http.NewTenant(), Http.NewTenant());
        using var client = fx.CreateClient();
        var orderA = await Http.NewOrderAsync(client, a);
        await Http.NewOrderAsync(client, b);

        using var listB = await Http.GetAsync(client, "/api/orders", b);
        var orders = (await Http.JsonAsync(listB)).GetProperty("orders");
        Assert.Equal(1, orders.GetArrayLength());
        Assert.NotEqual(orderA, orders[0].GetProperty("orderId").GetGuid());

        using var getByB = await Http.GetAsync(client, $"/api/orders/{orderA}", b);
        Assert.Equal(HttpStatusCode.NotFound, getByB.StatusCode);
        using var notificationsByB = await Http.GetAsync(client, $"/api/orders/{orderA}/notifications", b);
        Assert.Equal(HttpStatusCode.NotFound, notificationsByB.StatusCode);
        using var getByA = await Http.GetAsync(client, $"/api/orders/{orderA}", a);
        Assert.Equal(HttpStatusCode.OK, getByA.StatusCode);
    }

    [Fact]
    public async Task ListOrders_IsNewestFirst_AndLimitIsValidated()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var first = await Http.NewOrderAsync(client, tenant);
        var second = await Http.NewOrderAsync(client, tenant);

        using var list = await Http.GetAsync(client, "/api/orders", tenant);
        var orders = (await Http.JsonAsync(list)).GetProperty("orders");
        Assert.Equal(second, orders[0].GetProperty("orderId").GetGuid());
        Assert.Equal(first, orders[1].GetProperty("orderId").GetGuid());

        using var bad = await Http.GetAsync(client, "/api/orders?limit=0", tenant);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }
}

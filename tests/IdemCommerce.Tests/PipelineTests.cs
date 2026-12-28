using System.Net;
using IdemCommerce.Tests.Infrastructure;
using IdemPipeline.DeadLetter;
using IdemPipeline.Outbox;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Tests;

[Collection(ApiCollection.Name)]
public sealed class PipelineTests(ApiFixture fx)
{
    [Fact]
    public async Task Dispatcher_DeliversOrderCreated_AndConsumerWritesExactlyOneNotification()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.NewOrderAsync(client, tenant);

        var message = await fx.WaitForAsync(
            db => db.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.AggregateType == "Order" && m.AggregateId == orderId.ToString()),
            m => m.Status == OutboxStatus.Dispatched);
        Assert.Equal(OutboxStatus.Dispatched, message.Status);

        var notification = Assert.Single(await fx.QueryAsync(db => db.Notifications.AsNoTracking().Where(n => n.OrderId == orderId).ToListAsync()));
        Assert.Equal("OrderCreated", notification.EventType);
        Assert.Equal(message.Id, notification.MessageId);
        Assert.Equal(1, fx.Flaky.HandledCount(message.Id));

        // The same fact through the public API.
        using var response = await Http.GetAsync(client, $"/api/orders/{orderId}/notifications", tenant);
        var list = (await Http.JsonAsync(response)).GetProperty("notifications");
        Assert.Equal(1, list.GetArrayLength());
        Assert.Equal("OrderCreated", list[0].GetProperty("eventType").GetString());
    }

    [Fact]
    public async Task OrderLifecycle_ProducesOneNotificationPerEvent()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        var orderId = await Http.PaidOrderAsync(client, tenant, 30m);
        using var refund = await Http.RefundAsync(client, tenant, Http.NewKey(), orderId, 30m);
        Assert.Equal(HttpStatusCode.Created, refund.StatusCode);

        var notifications = await fx.WaitForAsync(
            db => db.Notifications.AsNoTracking().Where(n => n.OrderId == orderId).ToListAsync(), n => n.Count >= 3);

        Assert.Equal(["OrderCreated", "PaymentCaptured", "RefundCreated"], notifications.Select(n => n.EventType).Order().ToArray());
    }

    [Fact]
    public async Task ReplayingADeadLetter_DoesNotDoubleApplyAnyConsumer()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();
        fx.Flaky.FailFor[tenant] = true;
        var orderId = await Http.NewOrderAsync(client, tenant);

        // 1. The flaky consumer fails (OrderNotificationConsumer already succeeded) -> dispatcher dead-letters the message.
        var deadLetter = (await fx.WaitForAsync(
            db => db.Set<DeadLetterMessage>().AsNoTracking().Where(d => d.TenantId == tenant).ToListAsync(), l => l.Count > 0)).Single();
        var messageId = deadLetter.SourceMessageId;
        Assert.Equal(1, await fx.QueryAsync(db => db.Notifications.CountAsync(n => n.MessageId == messageId)));
        Assert.Equal(0, fx.Flaky.HandledCount(messageId));

        // 2. It shows up in the tenant's DLQ listing.
        using var listed = await Http.GetAsync(client, "/api/dlq", tenant);
        Assert.Contains((await Http.JsonAsync(listed)).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == deadLetter.Id);

        // 3. The operator fixes the consumer and replays.
        fx.Flaky.FailFor.TryRemove(tenant, out _);
        using var replay = await Http.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", tenant, Http.NewKey());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var outbox = await fx.WaitForAsync(
            db => db.Set<OutboxMessage>().AsNoTracking().SingleAsync(m => m.Id == messageId), m => m.Status == OutboxStatus.Dispatched);
        Assert.Equal(OutboxStatus.Dispatched, outbox.Status);

        // 4. The failed consumer ran once; the one that had already succeeded was deduped by the inbox, not re-run.
        Assert.Equal(1, fx.Flaky.HandledCount(messageId));
        Assert.Equal(1, await fx.QueryAsync(db => db.Notifications.CountAsync(n => n.MessageId == messageId)));
        Assert.Equal(1, await fx.QueryAsync(db => db.Orders.CountAsync(o => o.TenantId == tenant)));

        // 5. A second replay of the same dead letter finds nothing left to replay.
        using var again = await Http.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", tenant, Http.NewKey());
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Equal(1, await fx.QueryAsync(db => db.Notifications.CountAsync(n => n.MessageId == messageId)));
    }

    [Fact]
    public async Task Dlq_IsTenantScoped_AndReplayOfAnotherTenantsEntryReturns404()
    {
        var owner = Http.NewTenant();
        var other = Http.NewTenant();
        using var client = fx.CreateClient();
        fx.Flaky.FailFor[owner] = true;
        await Http.NewOrderAsync(client, owner);
        var deadLetter = (await fx.WaitForAsync(
            db => db.Set<DeadLetterMessage>().AsNoTracking().Where(d => d.TenantId == owner).ToListAsync(), l => l.Count > 0)).Single();

        using var otherList = await Http.GetAsync(client, "/api/dlq", other);
        Assert.DoesNotContain((await Http.JsonAsync(otherList)).GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetGuid() == deadLetter.Id);
        using var otherReplay = await Http.PostAsync(client, $"/api/dlq/{deadLetter.Id}/replay", other, Http.NewKey());
        Assert.Equal(HttpStatusCode.NotFound, otherReplay.StatusCode);

        fx.Flaky.FailFor.TryRemove(owner, out _);
    }

    [Fact]
    public async Task AdminEndpoints_OutboxStuckAndAudit_AreReachable()
    {
        var tenant = Http.NewTenant();
        using var client = fx.CreateClient();

        using var stuck = await Http.GetAsync(client, "/api/outbox/stuck", tenant);
        using var audit = await Http.GetAsync(client, "/api/audit", tenant);

        Assert.Equal(HttpStatusCode.OK, stuck.StatusCode);
        Assert.Equal(HttpStatusCode.OK, audit.StatusCode);
    }
}

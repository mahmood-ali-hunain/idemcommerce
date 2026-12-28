using System.Text.Json;
using IdemCommerce.Api.Notifications;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Api.Orders;

public sealed record CreateOrderRequest(string? CustomerId, decimal Amount, string? Currency);

public sealed record OrderResponse(Guid OrderId, string CustomerId, decimal Amount, string Currency, string Status);

public sealed record OrderDetails(Guid OrderId, string CustomerId, decimal Amount, string Currency, string Status, DateTimeOffset CreatedAt);

public sealed record OrderListResponse(IReadOnlyList<OrderDetails> Orders);

public sealed record NotificationDetails(Guid Id, Guid MessageId, string EventType, string ConsumerName, DateTimeOffset CreatedAt);

public sealed record NotificationListResponse(Guid OrderId, IReadOnlyList<NotificationDetails> Notifications);

public static class OrderEndpoints
{
    public const string AggregateType = "Order";
    public const string OrderCreatedEventType = "OrderCreated";
    public const int DefaultListLimit = 100;
    public const int MaxListLimit = 500;

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapOrderEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/orders", CreateOrderAsync).RequireAuthorization(AuthPolicies.Tenant);
        app.MapGet("/api/orders", ListOrdersAsync).RequireAuthorization(AuthPolicies.Tenant);
        app.MapGet("/api/orders/{id:guid}", GetOrderAsync).RequireAuthorization(AuthPolicies.Tenant);
        app.MapGet("/api/orders/{id:guid}/notifications", ListNotificationsAsync).RequireAuthorization(AuthPolicies.Tenant);
        return app;
    }

    /// <summary>
    /// Runs inside the idempotency middleware's transaction: the Order, its OrderCreated outbox row and the
    /// idempotency key commit together, or not at all.
    /// </summary>
    private static async Task<IResult> CreateOrderAsync(
        CreateOrderRequest request,
        IdempotencyContext idempotency,
        AppDbContext db,
        IOutboxWriter outbox,
        TimeProvider clock,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(request.CustomerId) || request.CustomerId.Length > 128)
        {
            errors["customerId"] = ["CustomerId is required (max 128 characters)."];
        }

        Money.Validate(request.Amount, request.Currency, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var order = new Order(idempotency.TenantId, idempotency.Key, request.CustomerId!, request.Amount, request.Currency!, clock.GetUtcNow());
        var payload = JsonSerializer.Serialize(
            new { orderId = order.Id, tenantId = order.TenantId, customerId = order.CustomerId, amount = order.Amount, currency = order.Currency },
            PayloadJson);

        db.Orders.Add(order);
        await outbox.WriteAsync(new OutboxEvent(AggregateType, order.Id.ToString(), SequenceNumber: 1, OrderCreatedEventType, payload), ct);
        await db.SaveChangesAsync(ct);

        return TypedResults.Created($"/api/orders/{order.Id}",
            new OrderResponse(order.Id, order.CustomerId, order.Amount, order.Currency, order.Status));
    }

    private static async Task<IResult> ListOrdersAsync(
        HttpRequest http, AppDbContext db, [FromQuery] int? limit, CancellationToken ct)
    {
        if (!TenantContext.TryRead(http, out var tenantId, out var problem)
            || !TenantContext.TryReadLimit(limit, DefaultListLimit, MaxListLimit, out var take, out problem))
        {
            return problem!;
        }

        var orders = await db.Orders.AsNoTracking()
            .Where(o => o.TenantId == tenantId)
            .OrderByDescending(o => o.CreatedAt)
            .Take(take)
            .Select(o => new OrderDetails(o.Id, o.CustomerId, o.Amount, o.Currency, o.Status, o.CreatedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(new OrderListResponse(orders));
    }

    /// <summary>404 both when the order doesn't exist and when it belongs to another tenant.</summary>
    private static async Task<IResult> GetOrderAsync(Guid id, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (!TenantContext.TryRead(http, out var tenantId, out var problem))
        {
            return problem!;
        }

        var order = await db.Orders.AsNoTracking()
            .Where(o => o.Id == id && o.TenantId == tenantId)
            .Select(o => new OrderDetails(o.Id, o.CustomerId, o.Amount, o.Currency, o.Status, o.CreatedAt))
            .SingleOrDefaultAsync(ct);
        return order is null ? NotFound() : TypedResults.Ok(order);
    }

    /// <summary>The notifications the inbox consumer wrote for this order: proof each event was applied once.</summary>
    private static async Task<IResult> ListNotificationsAsync(Guid id, HttpRequest http, AppDbContext db, CancellationToken ct)
    {
        if (!TenantContext.TryRead(http, out var tenantId, out var problem))
        {
            return problem!;
        }

        if (!await db.Orders.AnyAsync(o => o.Id == id && o.TenantId == tenantId, ct))
        {
            return NotFound();
        }

        var notifications = await db.Set<Notification>().AsNoTracking()
            .Where(n => n.OrderId == id)
            .OrderBy(n => n.CreatedAt)
            .Select(n => new NotificationDetails(n.Id, n.MessageId, n.EventType, n.ConsumerName, n.CreatedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(new NotificationListResponse(id, notifications));
    }

    internal static IResult NotFound() =>
        TypedResults.Problem(statusCode: StatusCodes.Status404NotFound, title: "Order not found",
            detail: "No order with this id exists for this tenant.");
}

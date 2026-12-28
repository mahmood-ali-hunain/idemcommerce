using System.Text.Json;
using IdemCommerce.Api.Orders;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Security;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Api.Refunds;

public sealed record CreateRefundRequest(Guid OrderId, decimal Amount, string? Currency);

public sealed record RefundResponse(Guid RefundId, Guid OrderId, Guid PaymentId, decimal Amount, string Currency);

/// <summary>
/// A refund is its OWN aggregate ("Refund", sequence 1). Not checked: the CUMULATIVE amount of several refunds
/// against one payment; that needs a row lock on the payment (see IdemPipeline's "Known limits").
/// </summary>
public static class RefundEndpoints
{
    public const string AggregateType = "Refund";
    public const string RefundCreatedEventType = "RefundCreated";

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapRefundEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/refunds", CreateRefundAsync).RequireAuthorization(AuthPolicies.Tenant);
        return app;
    }

    private static async Task<IResult> CreateRefundAsync(
        CreateRefundRequest request,
        IdempotencyContext idempotency,
        AppDbContext db,
        IOutboxWriter outbox,
        TimeProvider clock,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.OrderId == Guid.Empty)
        {
            errors["orderId"] = ["OrderId is required."];
        }

        Money.Validate(request.Amount, request.Currency, errors);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Order and payment in one tenant-scoped query: another tenant's order is indistinguishable from a missing one.
        var order = await db.Orders.AsNoTracking()
            .Where(o => o.Id == request.OrderId && o.TenantId == idempotency.TenantId)
            .Select(o => new { o.Id })
            .SingleOrDefaultAsync(ct);
        if (order is null)
        {
            return OrderEndpoints.NotFound();
        }

        var payment = await db.Payments.AsNoTracking()
            .Where(p => p.OrderId == order.Id && p.TenantId == idempotency.TenantId)
            .Select(p => new { p.Id, p.Amount, p.Currency })
            .SingleOrDefaultAsync(ct);
        if (payment is null)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, title: "Order has no payment",
                detail: "An order can only be refunded after it has been paid.");
        }

        if (request.Amount > payment.Amount)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Refund amount exceeds payment amount.", detail: "Refund amount exceeds payment amount.");
        }

        if (!string.Equals(request.Currency, payment.Currency, StringComparison.OrdinalIgnoreCase))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status422UnprocessableEntity,
                title: "Currency mismatch.", detail: "Currency mismatch.");
        }

        var refund = new Refund(idempotency.TenantId, idempotency.Key, order.Id, payment.Id, request.Amount, request.Currency!, clock.GetUtcNow());
        var payload = JsonSerializer.Serialize(
            new { orderId = refund.OrderId, refundId = refund.Id, paymentId = refund.PaymentId, tenantId = refund.TenantId, amount = refund.Amount, currency = refund.Currency },
            PayloadJson);

        db.Refunds.Add(refund);
        await outbox.WriteAsync(new OutboxEvent(AggregateType, refund.Id.ToString(), SequenceNumber: 1, RefundCreatedEventType, payload), ct);
        await db.SaveChangesAsync(ct);

        return TypedResults.Created($"/api/refunds/{refund.Id}",
            new RefundResponse(refund.Id, refund.OrderId, refund.PaymentId, refund.Amount, refund.Currency));
    }
}

using System.Text.Json;
using IdemCommerce.Api.Orders;
using IdemPipeline.Idempotency;
using IdemPipeline.Outbox;
using IdemPipeline.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Api.Payments;

public sealed record CreatePaymentRequest(Guid OrderId);

public sealed record PaymentResponse(Guid PaymentId, Guid OrderId, decimal Amount, string Currency, string GatewayReference);

/// <summary>A stand-in for the external payment provider.</summary>
public interface IPaymentGateway
{
    /// <summary>Charges the card. Throws <see cref="TimeoutException"/> when the provider call timed out and the outcome is unknown.</summary>
    Task<string> ChargeAsync(Guid orderId, decimal amount, string currency, string idempotencyKey, bool simulateTimeout, CancellationToken ct);
}

public sealed class SimulatedPaymentGateway : IPaymentGateway
{
    public Task<string> ChargeAsync(Guid orderId, decimal amount, string currency, string idempotencyKey, bool simulateTimeout, CancellationToken ct) =>
        simulateTimeout
            // The request "left the building"; we never saw the answer. The charge may or may not have happened.
            ? Task.FromException<string>(new TimeoutException("Simulated payment gateway timeout."))
            : Task.FromResult($"sim_{Guid.NewGuid():N}");
}

public static class PaymentEndpoints
{
    public const string AggregateType = "Payment";
    public const string PaymentCapturedEventType = "PaymentCaptured";

    /// <summary>Enables ?simulate-uncertain=true. Development/Testing only; startup throws if on in Production.</summary>
    public const string AllowSimulatedUncertaintySetting = "FaultInjection:AllowSimulatedUncertainty";

    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapPaymentEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/payments", CreatePaymentAsync).RequireAuthorization(AuthPolicies.Tenant);
        return app;
    }

    private static async Task<IResult> CreatePaymentAsync(
        CreatePaymentRequest request,
        IdempotencyContext idempotency,
        AppDbContext db,
        IPaymentGateway gateway,
        IOutboxWriter outbox,
        TimeProvider clock,
        IConfiguration configuration,
        IWebHostEnvironment environment,
        [FromQuery(Name = "simulate-uncertain")] bool? simulateUncertain,
        CancellationToken ct)
    {
        var hooksAllowed = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        if (simulateUncertain == true && !(hooksAllowed && configuration.GetValue<bool>(AllowSimulatedUncertaintySetting)))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Fault injection disabled",
                detail: "The simulate-* query parameters are not available in this environment.");
        }

        if (request.OrderId == Guid.Empty)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["orderId"] = ["OrderId is required."] });
        }

        // Tracked: the order is marked Paid in the same transaction as the payment.
        var order = await db.Orders.SingleOrDefaultAsync(o => o.Id == request.OrderId && o.TenantId == idempotency.TenantId, ct);
        if (order is null)
        {
            return OrderEndpoints.NotFound();
        }

        if (await db.Payments.AnyAsync(p => p.OrderId == order.Id, ct))
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status409Conflict, title: "Order already paid",
                detail: "This order already has a payment.");
        }

        string gatewayReference;
        try
        {
            gatewayReference = await gateway.ChargeAsync(order.Id, order.Amount, order.Currency, idempotency.Key, simulateUncertain == true, ct);
        }
        catch (TimeoutException ex)
        {
            // We cannot tell whether the provider charged the card. The middleware discards local writes, marks the
            // key Uncertain and blocks retries until an operator resolves it.
            throw new UncertainOutcomeException($"Payment provider timed out for order {order.Id}: {ex.Message}");
        }

        var payment = new Payment(idempotency.TenantId, idempotency.Key, order.Id, order.Amount, order.Currency, gatewayReference, clock.GetUtcNow());
        order.MarkPaid();

        var payload = JsonSerializer.Serialize(
            new { orderId = order.Id, paymentId = payment.Id, tenantId = order.TenantId, amount = payment.Amount, currency = payment.Currency },
            PayloadJson);
        db.Payments.Add(payment);
        await outbox.WriteAsync(new OutboxEvent(AggregateType, payment.Id.ToString(), SequenceNumber: 1, PaymentCapturedEventType, payload), ct);
        await db.SaveChangesAsync(ct);

        return TypedResults.Created($"/api/payments/{payment.Id}",
            new PaymentResponse(payment.Id, payment.OrderId, payment.Amount, payment.Currency, payment.GatewayReference));
    }
}

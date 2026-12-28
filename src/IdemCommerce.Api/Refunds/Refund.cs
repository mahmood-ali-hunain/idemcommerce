namespace IdemCommerce.Api.Refunds;

public sealed class Refund
{
    private Refund()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        Currency = null!;
    }

    public Refund(string tenantId, string idempotencyKey, Guid orderId, Guid paymentId, decimal amount, string currency, DateTimeOffset createdAt)
    {
        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        OrderId = orderId;
        PaymentId = paymentId;
        Amount = amount;
        Currency = currency.ToUpperInvariant();
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public Guid OrderId { get; private set; }
    public Guid PaymentId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

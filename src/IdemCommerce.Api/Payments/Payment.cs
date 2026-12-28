namespace IdemCommerce.Api.Payments;

public sealed class Payment
{
    private Payment()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        Currency = null!;
        GatewayReference = null!;
    }

    public Payment(string tenantId, string idempotencyKey, Guid orderId, decimal amount, string currency, string gatewayReference, DateTimeOffset createdAt)
    {
        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        OrderId = orderId;
        Amount = amount;
        Currency = currency;
        GatewayReference = gatewayReference;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public Guid OrderId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string GatewayReference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

namespace IdemCommerce.Api.Orders;

public sealed class Order
{
    public const string StatusCreated = "Created";
    public const string StatusPaid = "Paid";

    // EF Core materialization.
    private Order()
    {
        TenantId = null!;
        IdempotencyKey = null!;
        CustomerId = null!;
        Currency = null!;
        Status = null!;
    }

    public Order(string tenantId, string idempotencyKey, string customerId, decimal amount, string currency, DateTimeOffset createdAt)
    {
        Id = Guid.CreateVersion7();
        TenantId = tenantId;
        IdempotencyKey = idempotencyKey;
        CustomerId = customerId;
        Amount = amount;
        Currency = currency.ToUpperInvariant();
        Status = StatusCreated;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public string TenantId { get; private set; }
    public string IdempotencyKey { get; private set; }
    public string CustomerId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; }
    public string Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void MarkPaid() => Status = StatusPaid;
}

using IdemCommerce.Api.Notifications;
using IdemCommerce.Api.Orders;
using IdemCommerce.Api.Payments;
using IdemCommerce.Api.Refunds;
using IdemPipeline.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Api;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // IdemPipeline's tables: idempotency keys, outbox, inbox, ordering, DLQ, audit.
        modelBuilder.ApplyIdemPipeline();

        modelBuilder.Entity<Order>(b =>
        {
            b.ToTable("Orders");
            b.HasKey(o => o.Id);
            b.Property(o => o.Id).ValueGeneratedNever();
            b.Property(o => o.TenantId).HasMaxLength(128).IsRequired();
            b.Property(o => o.IdempotencyKey).HasMaxLength(255).IsRequired();
            b.Property(o => o.CustomerId).HasMaxLength(128).IsRequired();
            b.Property(o => o.Amount).HasPrecision(19, 4);
            b.Property(o => o.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            b.Property(o => o.Status).HasMaxLength(32).IsRequired();
            // Defence in depth: even if the idempotency layer were bypassed, one key can't produce two orders.
            b.HasIndex(o => new { o.TenantId, o.IdempotencyKey }).IsUnique();
        });

        modelBuilder.Entity<Payment>(b =>
        {
            b.ToTable("Payments");
            b.HasKey(p => p.Id);
            b.Property(p => p.Id).ValueGeneratedNever();
            b.Property(p => p.TenantId).HasMaxLength(128).IsRequired();
            b.Property(p => p.IdempotencyKey).HasMaxLength(255).IsRequired();
            b.Property(p => p.Amount).HasPrecision(19, 4);
            b.Property(p => p.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            b.Property(p => p.GatewayReference).HasMaxLength(128).IsRequired();
            b.HasIndex(p => new { p.TenantId, p.IdempotencyKey }).IsUnique();
            // One successful payment per order, enforced by the database.
            b.HasIndex(p => p.OrderId).IsUnique();
        });

        modelBuilder.Entity<Refund>(b =>
        {
            b.ToTable("Refunds");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).ValueGeneratedNever();
            b.Property(r => r.TenantId).HasMaxLength(128).IsRequired();
            b.Property(r => r.IdempotencyKey).HasMaxLength(255).IsRequired();
            b.Property(r => r.Amount).HasPrecision(19, 4);
            b.Property(r => r.Currency).HasMaxLength(3).IsFixedLength().IsRequired();
            b.HasIndex(r => new { r.TenantId, r.IdempotencyKey }).IsUnique();
            b.HasIndex(r => r.OrderId);
        });

        modelBuilder.Entity<Notification>(b =>
        {
            b.ToTable("Notifications");
            b.HasKey(n => n.Id);
            b.Property(n => n.Id).ValueGeneratedNever();
            b.Property(n => n.ConsumerName).HasMaxLength(128).IsRequired();
            b.Property(n => n.EventType).HasMaxLength(128).IsRequired();
            b.Property(n => n.Payload).HasColumnType("jsonb").IsRequired();
            // One notification per (consumer, message): the backstop behind the inbox's own dedupe.
            b.HasIndex(n => new { n.ConsumerName, n.MessageId }).IsUnique();
            b.HasIndex(n => n.OrderId);
        });
    }
}

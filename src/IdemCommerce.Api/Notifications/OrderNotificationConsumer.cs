using System.Text.Json;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using Microsoft.EntityFrameworkCore;

namespace IdemCommerce.Api.Notifications;

/// <summary>
/// Turns every order/payment/refund event into one <see cref="Notification"/> row for its order.
/// Runs inside the inbox transaction, so the row commits together with the inbox row and the ordering update.
/// The insert is ON CONFLICT DO NOTHING: a unique violation would abort the surrounding PostgreSQL transaction.
/// </summary>
public sealed partial class OrderNotificationConsumer(
    AppDbContext db,
    TimeProvider clock,
    ILogger<OrderNotificationConsumer> logger) : IInboxConsumer
{
    public const string Name = "order-notification";

    public string ConsumerName => Name;

    public async Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        using var doc = JsonDocument.Parse(message.Payload);
        if (!doc.RootElement.TryGetProperty("orderId", out var orderIdProp) || !orderIdProp.TryGetGuid(out var orderId))
        {
            // Poison message: no retry will fix it. Throwing lets the dispatcher retry, then dead-letter it.
            throw new InvalidOperationException($"Event {message.Id} has no orderId.");
        }

        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "Notifications" ("Id", "ConsumerName", "MessageId", "OrderId", "EventType", "Payload", "CreatedAt")
            VALUES ({Guid.CreateVersion7()}, {Name}, {message.Id}, {orderId}, {message.EventType}, CAST({message.Payload} AS jsonb), {clock.GetUtcNow()})
            ON CONFLICT ("ConsumerName", "MessageId") DO NOTHING
            """, ct);

        if (inserted == 0)
        {
            LogDuplicate(logger, message.Id);
        }
        else
        {
            LogCreated(logger, message.Id, message.EventType);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "order-notification: created for message {MessageId} ({EventType})")]
    private static partial void LogCreated(ILogger logger, Guid messageId, string eventType);

    [LoggerMessage(Level = LogLevel.Debug, Message = "order-notification: message {MessageId} already has a Notification; skipped.")]
    private static partial void LogDuplicate(ILogger logger, Guid messageId);
}

namespace IdemCommerce.Api.Notifications;

/// <summary>
/// The effect of <see cref="OrderNotificationConsumer"/>: one row per (consumer, outbox message), so an event can
/// produce at most one notification even if it is delivered again.
/// </summary>
public sealed class Notification
{
    private Notification()
    {
        ConsumerName = null!;
        EventType = null!;
        Payload = null!;
    }

    public Guid Id { get; private set; }
    public string ConsumerName { get; private set; }
    public Guid MessageId { get; private set; }
    public Guid OrderId { get; private set; }
    public string EventType { get; private set; }
    public string Payload { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
}

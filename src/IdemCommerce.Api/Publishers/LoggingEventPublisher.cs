using IdemPipeline.Inbox;
using IdemPipeline.Outbox;

namespace IdemCommerce.Api.Publishers;

/// <summary>
/// The app's <see cref="IEventPublisher"/>: the "transport" step (here only a log line, a real system would call a
/// broker) followed by delivery to the in-process inbox consumers.
///
/// <c>AddIdemPipelineInbox()</c> registers IdemPipeline's inbox-aware publisher as THE publisher; registering a
/// custom publisher after it would silently bypass the inbox and the consumers. So this one delegates to
/// <see cref="InboxAwareEventPublisher"/> (public, registered explicitly in Program.cs) after its own work.
/// </summary>
public sealed partial class LoggingEventPublisher(
    ILogger<LoggingEventPublisher> logger,
    InboxAwareEventPublisher inbox) : IEventPublisher
{
    public async Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        LogPublishing(logger, message.Id, message.EventType, message.AggregateType, message.AggregateId, message.SequenceNumber);
        await inbox.PublishAsync(message, ct);
    }

    // Ids only, never the payload.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "IdemCommerce publish {MessageId} type={EventType} aggregate={AggregateType}/{AggregateId} seq={SequenceNumber}")]
    private static partial void LogPublishing(
        ILogger logger, Guid messageId, string eventType, string aggregateType, string aggregateId, long sequenceNumber);
}

using IdemPipeline.Outbox;

namespace IdemCommerce.Api.Publishers;

/// <summary>
/// The app's transport: here only a log line, a real system would call a broker. Registered with
/// <c>AddIdemPipelinePublisher&lt;T&gt;()</c>, which wraps it so delivery to the inbox consumers still happens.
/// </summary>
public sealed partial class LoggingEventPublisher(ILogger<LoggingEventPublisher> logger) : IEventPublisher
{
    public Task PublishAsync(OutboxMessage message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        LogPublishing(logger, message.Id, message.EventType, message.AggregateType, message.AggregateId, message.SequenceNumber);
        return Task.CompletedTask;
    }

    // Ids only, never the payload.
    [LoggerMessage(Level = LogLevel.Information,
        Message = "IdemCommerce publish {MessageId} type={EventType} aggregate={AggregateType}/{AggregateId} seq={SequenceNumber}")]
    private static partial void LogPublishing(
        ILogger logger, Guid messageId, string eventType, string aggregateType, string aggregateId, long sequenceNumber);
}

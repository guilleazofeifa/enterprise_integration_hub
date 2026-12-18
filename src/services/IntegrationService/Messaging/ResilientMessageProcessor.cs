using IntegrationService.Erp;

namespace IntegrationService.Messaging;

/// <summary>
/// Runs the handler for one message and absorbs ERP outages: while the circuit is open the message is held (its Service Bus
/// lock is renewed by the processor) and retried after the pause, instead of being abandoned, which would spend one of its
/// few delivery attempts per circuit cycle. After <see cref="CircuitWaitLimit"/> pauses it gives up and abandons the message.
/// </summary>
public sealed partial class ResilientMessageProcessor(IIntegrationHandler handler, ProcessingGate gate, ILogger<ResilientMessageProcessor> logger)
{
    /// <summary>With the default 30s break this holds a message for about 5 minutes before falling back to redelivery.</summary>
    public const int CircuitWaitLimit = 10;

    public async Task ProcessAsync(IntegrationMessage message, CancellationToken ct)
    {
        for (var waits = 0; ; waits++)
        {
            using var ticket = await gate.EnterAsync(ct);
            try
            {
                await handler.HandleAsync(message, ct);
                gate.MarkHealthy();
                return;
            }
            catch (CircuitOpenException e) when (waits < CircuitWaitLimit)
            {
                gate.PauseFor(e.RetryAfter);
                LogWaiting(message.EventType, message.MessageId, e.RetryAfter.TotalSeconds, waits + 1);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "ERP circuit is open; holding {EventType} (message {MessageId}) for {Seconds:0.#}s (pause {Pause}).")]
    private partial void LogWaiting(string eventType, string messageId, double seconds, int pause);
}

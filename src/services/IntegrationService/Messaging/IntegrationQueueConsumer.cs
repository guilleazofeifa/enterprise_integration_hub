using Azure.Messaging.ServiceBus;
using Hub.Common;
using Hub.Messaging;
using IntegrationService.Erp;

namespace IntegrationService.Messaging;

/// <summary>Queue Pattern consumer: reads <c>integration-queue</c> and hands each message to <see cref="IIntegrationHandler"/>.</summary>
public sealed partial class IntegrationQueueConsumer(
    ServiceBusSettings settings,
    ResilientMessageProcessor messageProcessor,
    ErpResilienceOptions resilience,
    ILogger<IntegrationQueueConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var client = settings.CreateClient();
        await using var processor = client.CreateProcessor(Queues.Integration, new ServiceBusProcessorOptions
        {
            MaxConcurrentCalls = 4,
            // Held messages (open ERP circuit) keep their lock for the whole pause budget; see ResilientMessageProcessor.
            MaxAutoLockRenewalDuration = resilience.MaxHoldDuration(ResilientMessageProcessor.CircuitWaitLimit),
            // The handler succeeding completes the message; throwing abandons it (redelivery, then DLQ).
            AutoCompleteMessages = true,
            ReceiveMode = ServiceBusReceiveMode.PeekLock,
        });

        processor.ProcessMessageAsync += OnMessageAsync;
        processor.ProcessErrorAsync += OnErrorAsync;

        await processor.StartProcessingAsync(stoppingToken);
        LogStarted(Queues.Integration);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }

        await processor.StopProcessingAsync(CancellationToken.None);
    }

    private async Task OnMessageAsync(ProcessMessageEventArgs args)
    {
        var message = args.Message;
        var correlationId = message.CorrelationId
            ?? (message.ApplicationProperties.TryGetValue(MessageProperties.CorrelationId, out var value) ? value as string : null);
        var eventType = message.Subject
            ?? (message.ApplicationProperties.TryGetValue(MessageProperties.EventType, out var type) ? type as string : null)
            ?? "unknown";

        var integrationMessage = new IntegrationMessage(
            message.MessageId,
            eventType,
            CorrelationId.Resolve(correlationId),
            message.DeliveryCount,
            message.Body);

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = integrationMessage.CorrelationId }))
        {
            try
            {
                await messageProcessor.ProcessAsync(integrationMessage, args.CancellationToken);
            }
            catch (TransientIntegrationException e)
            {
                // Rethrow so the message is abandoned and redelivered; log which event, and how close it is to the DLQ.
                LogRetrying(e, integrationMessage.EventType, integrationMessage.MessageId, integrationMessage.DeliveryCount);
                throw;
            }
            catch (PermanentIntegrationException e)
            {
                // Retrying cannot help: park it for inspection right away instead of burning the delivery attempts.
                LogDeadLettered(e, integrationMessage.EventType, integrationMessage.MessageId);
                await args.DeadLetterMessageAsync(message, "PermanentFailure", e.Message, args.CancellationToken);
            }
        }
    }

    private Task OnErrorAsync(ProcessErrorEventArgs args)
    {
        LogProcessorError(args.Exception, args.ErrorSource.ToString(), args.EntityPath);
        return Task.CompletedTask;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Transient failure handling {EventType} (message {MessageId}, delivery {DeliveryCount}); it will be retried.")]
    private partial void LogRetrying(Exception exception, string eventType, string messageId, int deliveryCount);

    [LoggerMessage(Level = LogLevel.Error, Message = "Dead-lettering {EventType} (message {MessageId}): permanent failure.")]
    private partial void LogDeadLettered(Exception exception, string eventType, string messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consuming {Queue}.")]
    private partial void LogStarted(string queue);

    [LoggerMessage(Level = LogLevel.Error, Message = "Service Bus processor error ({Source}) on {EntityPath}.")]
    private partial void LogProcessorError(Exception exception, string source, string entityPath);
}

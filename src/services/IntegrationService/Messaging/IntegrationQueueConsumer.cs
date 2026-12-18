using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Hub.Common;
using Hub.Common.Observability;
using Hub.Messaging;
using IntegrationService.Erp;
using IntegrationService.Notifications;

namespace IntegrationService.Messaging;

/// <summary>Queue Pattern consumer: reads <c>integration-queue</c> and hands each message to <see cref="IIntegrationHandler"/>.</summary>
public sealed partial class IntegrationQueueConsumer(
    ServiceBusSettings settings,
    ResilientMessageProcessor messageProcessor,
    ErpResilienceOptions resilience,
    FailureNotifier notifier,
    NotificationDispatcher notifications,
    ILogger<IntegrationQueueConsumer> logger) : BackgroundService
{
    /// <summary>Handlers running at once; the idempotency claim lease allows for this many queueing behind each other.</summary>
    public const int MaxConcurrentCalls = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var client = settings.CreateClient();
        await using var processor = client.CreateProcessor(Queues.Integration, new ServiceBusProcessorOptions
        {
            MaxConcurrentCalls = MaxConcurrentCalls,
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

        // Child of the Service Bus SDK's process span, so the trace continues from the publisher through the queue to the ERP call.
        using var activity = HubTelemetry.Source.StartActivity("integration.handle", ActivityKind.Consumer);
        activity?.SetTag(HubTelemetry.CorrelationTag, integrationMessage.CorrelationId);
        activity?.SetTag("messaging.message.id", integrationMessage.MessageId);
        activity?.SetTag("hub.event_type", integrationMessage.EventType);
        activity?.SetTag("messaging.delivery_count", integrationMessage.DeliveryCount);
        var started = Stopwatch.GetTimestamp();

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = integrationMessage.CorrelationId }))
        {
            try
            {
                await messageProcessor.ProcessAsync(integrationMessage, args.CancellationToken);
                IntegrationMetrics.Record(integrationMessage.EventType, IntegrationMetrics.Completed, Stopwatch.GetElapsedTime(started));
            }
            catch (TransientIntegrationException e)
            {
                // Rethrow so the message is abandoned and redelivered; log which event, and how close it is to the DLQ.
                LogRetrying(e, integrationMessage.EventType, integrationMessage.MessageId, integrationMessage.DeliveryCount);
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
                IntegrationMetrics.Record(integrationMessage.EventType, IntegrationMetrics.Retried, Stopwatch.GetElapsedTime(started));
                // Queued, not awaited: the message lock must never wait on a notification (see NotificationDispatcher).
                notifications.Enqueue(ct => notifier.OnTransientFailureAsync(integrationMessage, e, ct));
                throw;
            }
            catch (PermanentIntegrationException e)
            {
                // Retrying cannot help: park it for inspection right away instead of burning the delivery attempts.
                var handled = Stopwatch.GetElapsedTime(started); // handling time only, not the settlement call below
                LogDeadLettered(e, integrationMessage.EventType, integrationMessage.MessageId);
                IntegrationMetrics.Record(integrationMessage.EventType, IntegrationMetrics.DeadLettered, handled);
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
                await args.DeadLetterMessageAsync(message, "PermanentFailure", e.Message, args.CancellationToken);
                notifications.Enqueue(ct => notifier.OnPermanentFailureAsync(integrationMessage, e, ct));
            }
#pragma warning disable CA1031 // Anything else (a store outage, a bug) is retried by the broker like a transient failure, and must be announced the same way.
            catch (Exception e) when (e is not OperationCanceledException)
#pragma warning restore CA1031
            {
                LogRetrying(e, integrationMessage.EventType, integrationMessage.MessageId, integrationMessage.DeliveryCount);
                IntegrationMetrics.Record(integrationMessage.EventType, IntegrationMetrics.Error, Stopwatch.GetElapsedTime(started));
                activity?.SetStatus(ActivityStatusCode.Error, e.Message);
                notifications.Enqueue(ct => notifier.OnTransientFailureAsync(integrationMessage, e, ct));
                throw;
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

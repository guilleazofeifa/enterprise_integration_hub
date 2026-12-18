using Hub.Common.Persistence;
using Hub.Common.Observability;
using Hub.Messaging;
using IntegrationService.Erp;
using IntegrationService.Messaging;
using IntegrationService.Notifications;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "integration-service");

var resilience = builder.Configuration.GetSection(ErpResilienceOptions.SectionName).Get<ErpResilienceOptions>() ?? new ErpResilienceOptions();
resilience.Validate();
builder.Services.AddSingleton(resilience);

// ERP adapter when Erp:BaseUrl is set (the ERP mock locally and in dev); otherwise just log what arrives.
var erpBaseUrl = builder.Configuration["Erp:BaseUrl"];
if (!string.IsNullOrWhiteSpace(erpBaseUrl))
{
    builder.Services.AddErpClient(erpBaseUrl, resilience);
    builder.Services.AddSingleton<ErpIntegrationHandler>();
    builder.Services.AddSingleton<IIntegrationHandler>(sp =>
        new IdempotentIntegrationHandler(sp.GetRequiredService<ErpIntegrationHandler>(), sp.GetRequiredService<IProcessedMessageStore>(), sp.GetRequiredService<ILogger<IdempotentIntegrationHandler>>()));
}
else
{
    builder.Services.AddSingleton<LoggingIntegrationHandler>();
    builder.Services.AddSingleton<IIntegrationHandler>(sp =>
        new IdempotentIntegrationHandler(sp.GetRequiredService<LoggingIntegrationHandler>(), sp.GetRequiredService<IProcessedMessageStore>(), sp.GetRequiredService<ILogger<IdempotentIntegrationHandler>>()));
}

// Remember processed message ids in Cosmos (ProcessedMessages) when configured; in memory otherwise (local development).
var cosmos = builder.Configuration.GetSection(CosmosExtensions.SectionName).Get<CosmosSettings>();
if (cosmos is not null && (!string.IsNullOrWhiteSpace(cosmos.Endpoint) || !string.IsNullOrWhiteSpace(cosmos.ConnectionString)))
{
    builder.Services.AddHubCosmos(builder.Configuration);
    builder.Services.AddSingleton<IProcessedMessageStore, CosmosProcessedMessageStore>();
}
else
{
    builder.Services.AddSingleton<IProcessedMessageStore, InMemoryProcessedMessageStore>();
}

builder.Services.AddSingleton(TimeProvider.System);

var notifications = builder.Configuration.GetSection(NotificationOptions.SectionName).Get<NotificationOptions>() ?? new NotificationOptions();
notifications.Validate();
builder.Services.AddSingleton(notifications);
// Failure notifications are published to Service Bus (a logging no-op without a broker).
builder.Services.AddHubMessaging(builder.Configuration);
builder.Services.AddSingleton<FailureTracker>();
builder.Services.AddSingleton<FailureNotifier>();
builder.Services.AddSingleton<NotificationDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NotificationDispatcher>());
builder.Services.AddSingleton<ProcessingGate>();
builder.Services.AddSingleton<ResilientMessageProcessor>();

// Consume integration-queue only when Service Bus is configured, so the service still starts locally without a broker.
var serviceBus = builder.Configuration.GetServiceBusSettings();
if (serviceBus.IsConfigured)
{
    builder.Services.AddSingleton(serviceBus);
    builder.Services.AddHostedService<IntegrationQueueConsumer>();
}

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ok" }));

app.Run();

public partial class Program { }

using Hub.Messaging;
using IntegrationService.Erp;
using IntegrationService.Messaging;

var builder = WebApplication.CreateBuilder(args);

var resilience = builder.Configuration.GetSection(ErpResilienceOptions.SectionName).Get<ErpResilienceOptions>() ?? new ErpResilienceOptions();
resilience.Validate();
builder.Services.AddSingleton(resilience);

// ERP adapter when Erp:BaseUrl is set (the ERP mock locally and in dev); otherwise just log what arrives.
var erpBaseUrl = builder.Configuration["Erp:BaseUrl"];
if (!string.IsNullOrWhiteSpace(erpBaseUrl))
{
    builder.Services.AddErpClient(erpBaseUrl, resilience);
    builder.Services.AddSingleton<IIntegrationHandler, ErpIntegrationHandler>();
}
else
{
    builder.Services.AddSingleton<IIntegrationHandler, LoggingIntegrationHandler>();
}

builder.Services.AddSingleton(TimeProvider.System);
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

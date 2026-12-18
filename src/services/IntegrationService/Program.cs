using Hub.Messaging;
using IntegrationService.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<IIntegrationHandler, LoggingIntegrationHandler>();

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

using Hub.Messaging;
using IntegrationService.Erp;
using IntegrationService.Messaging;

var builder = WebApplication.CreateBuilder(args);

// ERP adapter when Erp:BaseUrl is set (the ERP mock locally and in dev); otherwise just log what arrives.
var erpBaseUrl = builder.Configuration["Erp:BaseUrl"];
if (!string.IsNullOrWhiteSpace(erpBaseUrl))
{
    // Named client so Sprint 8 can attach retry (exponential backoff) and circuit breaker handlers in one place.
    builder.Services.AddHttpClient(ErpClient.HttpClientName, client =>
    {
        // Trailing slash so a path prefix (https://gw/erp/v1/) is preserved when requests use relative paths.
        client.BaseAddress = new Uri(erpBaseUrl.TrimEnd('/') + "/", UriKind.Absolute);
        client.Timeout = TimeSpan.FromSeconds(10);
    });
    builder.Services.AddSingleton<IErpClient, ErpClient>();
    builder.Services.AddSingleton<IIntegrationHandler, ErpIntegrationHandler>();
}
else
{
    builder.Services.AddSingleton<IIntegrationHandler, LoggingIntegrationHandler>();
}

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

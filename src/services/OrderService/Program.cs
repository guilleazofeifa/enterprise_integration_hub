using System.Security.Claims;
using Hub.Common.Cors;
using Hub.Common.Health;
using Hub.Common.Persistence;
using Hub.Common.Observability;
using Hub.Common;
using Hub.Common.Security;
using Hub.Messaging;
using Hub.Messaging.Outbox;
using OrderService.Orders;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "order-service");

builder.Services.AddHubSecurity(builder.Configuration);
builder.Services.AddHubCosmos(builder.Configuration);
builder.Services.AddHubMessaging(builder.Configuration);
builder.Services.AddSingleton<CosmosOrderRepository>();
builder.Services.AddSingleton<IOrderRepository>(sp => sp.GetRequiredService<CosmosOrderRepository>());
builder.Services.AddHubOutboxRelay<CosmosOrderRepository>(builder.Configuration, repository => repository.GetContainerAsync(), "customerId");
builder.AddHubCors("GET", "POST", "PUT");

var app = builder.Build();

app.UseHubCors();

app.UseHubCorrelation();
app.UseAuthentication();
app.UseAuthorization();

app.MapHubHealth();

app.MapGet("/whoami", (ClaimsPrincipal user) => Results.Ok(new
{
    subject = user.FindFirst("sub")?.Value,
    scopes = user.FindAll("scp").Select(claim => claim.Value),
    roles = user.FindAll("roles").Select(claim => claim.Value)
})).RequireAuthorization("orders.read");

app.MapOrderEndpoints();

app.Run();

public partial class Program { }

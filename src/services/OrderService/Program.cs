using System.Security.Claims;
using Hub.Common.Health;
using Hub.Common.Persistence;
using Hub.Common;
using Hub.Common.Security;
using Hub.Messaging;
using OrderService.Orders;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHubSecurity(builder.Configuration);
builder.Services.AddHubCosmos(builder.Configuration);
builder.Services.AddHubMessaging(builder.Configuration);
builder.Services.AddSingleton<IOrderRepository, CosmosOrderRepository>();
builder.Services.AddCors(o => o.AddPolicy("dev-spa", p => p
    .WithOrigins("http://localhost:4200")
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseCors("dev-spa");
}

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

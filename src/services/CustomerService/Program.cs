using System.Security.Claims;
using Hub.Common.Health;
using Hub.Common.Persistence;
using Hub.Common.Observability;
using Hub.Common;
using Hub.Common.Security;
using Hub.Messaging;
using Hub.Messaging.Outbox;
using CustomerService.Customers;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "customer-service");

builder.Services.AddHubSecurity(builder.Configuration);
builder.Services.AddHubCosmos(builder.Configuration);
builder.Services.AddHubMessaging(builder.Configuration);
builder.Services.AddSingleton<CosmosCustomerRepository>();
builder.Services.AddSingleton<ICustomerRepository>(sp => sp.GetRequiredService<CosmosCustomerRepository>());
builder.Services.AddHubOutboxRelay<CosmosCustomerRepository>(builder.Configuration, repository => repository.GetContainerAsync(), "id");
builder.Services.AddCors(o => o.AddPolicy("dev-spa", p => p
    .WithOrigins("http://localhost:4200")
    .AllowAnyHeader()
    .WithMethods("GET", "POST", "PUT")));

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
})).RequireAuthorization("customers.read");

app.MapCustomerEndpoints();

app.Run();

public partial class Program { }

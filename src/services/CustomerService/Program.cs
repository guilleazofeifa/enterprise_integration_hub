using System.Security.Claims;
using Hub.Common.Health;
using Hub.Common.Persistence;
using Hub.Common;
using Hub.Common.Security;
using Hub.Messaging;
using CustomerService.Customers;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHubSecurity(builder.Configuration);
builder.Services.AddHubCosmos(builder.Configuration);
builder.Services.AddHubMessaging(builder.Configuration);
builder.Services.AddSingleton<ICustomerRepository, CosmosCustomerRepository>();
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

using System.Security.Claims;
using Hub.Common.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHubSecurity(builder.Configuration);
builder.Services.AddCors(o => o.AddPolicy("dev-spa", p => p
    .WithOrigins("http://localhost:4200")
    .AllowAnyHeader()
    .AllowAnyMethod()));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.UseCors("dev-spa");
}

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.MapGet("/whoami", (ClaimsPrincipal user) => Results.Ok(new
{
    subject = user.FindFirst("sub")?.Value,
    scopes = user.FindAll("scp").Select(claim => claim.Value)
})).RequireAuthorization("orders.read");

app.Run();

public partial class Program { }

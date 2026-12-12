using System.Security.Claims;
using Hub.Common.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddHubSecurity(builder.Configuration);

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new { status = "ok" })).AllowAnonymous();

app.MapGet("/whoami", (ClaimsPrincipal user) => Results.Ok(new
{
    subject = user.FindFirst("sub")?.Value,
    scopes = user.FindAll("scp").Select(claim => claim.Value)
})).RequireAuthorization("customers.read");

app.Run();

public partial class Program { }

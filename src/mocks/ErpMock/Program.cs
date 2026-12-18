using ErpMock.Erp;
using Hub.Common.Observability;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "erp-mock");

builder.Services.AddSingleton<ErpStore>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton(sp => sp.GetRequiredService<IConfiguration>().GetSection(CallbackSettings.SectionName).Get<CallbackSettings>() ?? new CallbackSettings());
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp =>
{
    var faults = new FaultState();
    var configured = sp.GetRequiredService<IConfiguration>().GetSection("Faults").Get<FaultSettings>();
    if (configured is not null)
    {
        faults.Current = configured;
    }

    return faults;
});

var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/live", () => Results.Ok(new { status = "ok" }));
app.MapGet("/health/ready", () => Results.Ok(new { status = "ok" }));

app.MapErpEndpoints();
app.MapErpCallbackEndpoints();

app.Run();

public partial class Program { }

using ErpMock.Erp;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<ErpStore>();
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

app.Run();

public partial class Program { }

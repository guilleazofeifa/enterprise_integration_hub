using Azure.Core;
using CallbackFunction.Callbacks;
using Hub.Common.Observability;
using Hub.Common.Security;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "callback-function");
builder.ConfigureFunctionsWebApplication();

var options = builder.Configuration.GetSection(CallbackOptions.SectionName).Get<CallbackOptions>() ?? new CallbackOptions();
options.Validate(); // refuse to start with a missing or weak signing secret
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);

var orderBaseUrl = builder.Configuration["OrderService:BaseUrl"]
    ?? throw new InvalidOperationException("OrderService:BaseUrl is required.");
var audience = builder.Configuration["OrderService:Audience"];

var client = builder.Services.AddHttpClient<IOrderServiceClient, OrderServiceClient>(http =>
{
    http.BaseAddress = new Uri(orderBaseUrl.EndsWith('/') ? orderBaseUrl : orderBaseUrl + "/");
    http.Timeout = TimeSpan.FromSeconds(10);
});

// The Order Service needs an Entra ID token. Calling it without one is an explicit local-development opt-in, never a silent default.
var allowAnonymous = builder.Configuration.GetValue<bool>("OrderService:AllowAnonymous");
if (string.IsNullOrWhiteSpace(audience) && !allowAnonymous)
{
    throw new InvalidOperationException("OrderService:Audience is required (set OrderService:AllowAnonymous=true only for local runs without authentication).");
}

if (!string.IsNullOrWhiteSpace(audience))
{
    builder.Services.AddSingleton<TokenCredential>(_ => AzureCredentialFactory.Create());
    client.AddHttpMessageHandler(sp => new BearerTokenHandler(sp.GetRequiredService<TokenCredential>(), $"{audience.TrimEnd('/')}/.default"));
}

builder.Services.AddSingleton<ErpCallbackHandler>();

builder.Build().Run();

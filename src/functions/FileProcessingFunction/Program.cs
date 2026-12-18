using Azure.Storage.Blobs;
using FileProcessingFunction.Spool;
using Hub.Common.Observability;
using Hub.Common.Security;
using Hub.Messaging;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);
builder.Services.AddHubObservability(builder.Configuration, "file-processing-function");

var options = builder.Configuration.GetSection(SpoolOptions.SectionName).Get<SpoolOptions>() ?? new SpoolOptions();
options.Validate();
builder.Services.AddSingleton(options);
builder.Services.AddSingleton(TimeProvider.System);

// Rows go to integration-queue. Without Service Bus the publisher refuses outbox-style events, so a misconfigured function fails
// loudly (and the file stays in "incoming") instead of archiving rows that were never sent.
builder.Services.AddHubMessaging(builder.Configuration);

// Same storage account the trigger watches: IncomingStorage__serviceUri (managed identity) or IncomingStorage (connection string, Azurite).
builder.Services.AddSingleton(sp =>
{
    var configuration = sp.GetRequiredService<IConfiguration>();
    var serviceUri = configuration["IncomingStorage:serviceUri"] ?? configuration["IncomingStorage__serviceUri"];
    return !string.IsNullOrWhiteSpace(serviceUri)
        ? new BlobServiceClient(new Uri(serviceUri), AzureCredentialFactory.Create())
        : new BlobServiceClient(configuration["IncomingStorage"]
            ?? throw new InvalidOperationException("IncomingStorage (connection string) or IncomingStorage__serviceUri is required."));
});
builder.Services.AddSingleton<ISpoolStore, BlobSpoolStore>();
builder.Services.AddSingleton<SpoolProcessor>();

builder.Build().Run();

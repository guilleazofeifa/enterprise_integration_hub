using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hub.Common.Persistence;

public static class CosmosExtensions
{
    public const string SectionName = "Cosmos";

    /// <summary>
    /// Registers a lazily created <see cref="CosmosClient"/>. Nothing connects (or fails) until first use,
    /// so services start without Cosmos configuration.
    /// <para>
    /// Locally, <c>Cosmos:ConnectionString</c> targets the emulator. In Azure, set <c>Cosmos:Endpoint</c>
    /// and the client authenticates with Microsoft Entra (Workload ID on AKS): no keys anywhere.
    /// </para>
    /// </summary>
    public static IServiceCollection AddHubCosmos(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        services.Configure<CosmosSettings>(section);

        services.AddSingleton(_ =>
        {
            var settings = section.Get<CosmosSettings>() ?? new CosmosSettings();
            var hasEndpoint = !string.IsNullOrWhiteSpace(settings.Endpoint);
            var hasConnectionString = !string.IsNullOrWhiteSpace(settings.ConnectionString);
            if (!hasEndpoint && !hasConnectionString)
            {
                throw new InvalidOperationException($"{SectionName}:Endpoint or {SectionName}:ConnectionString is required.");
            }

            var options = new CosmosClientOptions
            {
                ConnectionMode = ConnectionMode.Gateway,
                UseSystemTextJsonSerializerWithOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web),
            };

            if (settings.AcceptAnyServerCertificate)
            {
                // Local emulator only: it presents a self-signed certificate.
                options.HttpClientFactory = () => new HttpClient(new HttpClientHandler
                {
                    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
                });
            }

            // Endpoint (Entra) wins over a connection string so a deployed pod can never fall back to keys.
            return hasEndpoint
                ? new CosmosClient(settings.Endpoint, CreateCredential(), options)
                : new CosmosClient(settings.ConnectionString, options);
        });

        return services;
    }

    /// <summary>
    /// In a pod, the Workload ID webhook injects <c>AZURE_FEDERATED_TOKEN_FILE</c>: use exactly that credential
    /// rather than probing the default chain (IMDS, developer tools) with long timeouts. A pod without the token
    /// file (missing <c>azure.workload.identity/use</c> label or service account annotation) fails immediately
    /// with an actionable message. Outside Kubernetes (local dev against a real account) the default chain is used.
    /// </summary>
    private static TokenCredential CreateCredential()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE")))
        {
            return new WorkloadIdentityCredential();
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KUBERNETES_SERVICE_HOST")))
        {
            throw new InvalidOperationException(
                "Running in Kubernetes without a Workload ID token (AZURE_FEDERATED_TOKEN_FILE is not set). " +
                "Check the pod label azure.workload.identity/use=\"true\" and the service account's " +
                "azure.workload.identity/client-id annotation.");
        }

        return new DefaultAzureCredential();
    }
}

public sealed class CosmosSettings
{
    public string ConnectionString { get; set; } = string.Empty;

    /// <summary>Account endpoint for Entra authentication, e.g. https://acct.documents.azure.com:443/.</summary>
    public string Endpoint { get; set; } = string.Empty;

    public string Database { get; set; } = "hub";

    public bool AcceptAnyServerCertificate { get; set; }

    /// <summary>
    /// Create the database/containers on first use (emulator and local dev). In Azure they are provisioned
    /// by Bicep, because Entra data-plane roles cannot create databases: set this to false there.
    /// </summary>
    public bool CreateResources { get; set; } = true;
}

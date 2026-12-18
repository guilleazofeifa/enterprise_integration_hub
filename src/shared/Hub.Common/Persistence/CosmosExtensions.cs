using System.Text.Json;
using Hub.Common.Security;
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
                ? new CosmosClient(settings.Endpoint, AzureCredentialFactory.Create(), options)
                : new CosmosClient(settings.ConnectionString, options);
        });

        return services;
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

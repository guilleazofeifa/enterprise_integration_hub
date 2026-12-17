using System.Text.Json;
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
    /// </summary>
    public static IServiceCollection AddHubCosmos(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        services.Configure<CosmosSettings>(section);

        services.AddSingleton(_ =>
        {
            var settings = section.Get<CosmosSettings>() ?? new CosmosSettings();
            if (string.IsNullOrWhiteSpace(settings.ConnectionString))
            {
                throw new InvalidOperationException($"{SectionName}:ConnectionString is required.");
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

            return new CosmosClient(settings.ConnectionString, options);
        });

        return services;
    }
}

public sealed class CosmosSettings
{
    public string ConnectionString { get; set; } = string.Empty;

    public string Database { get; set; } = "hub";

    public bool AcceptAnyServerCertificate { get; set; }
}

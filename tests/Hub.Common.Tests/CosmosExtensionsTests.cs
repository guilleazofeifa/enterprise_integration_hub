using Hub.Common.Persistence;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hub.Common.Tests;

public class CosmosExtensionsTests
{
    private const string EmulatorConnectionString =
        "AccountEndpoint=http://localhost:8081/;AccountKey=dGVzdA==";

    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new ServiceCollection().AddHubCosmos(configuration).BuildServiceProvider();
    }

    [Fact]
    public void ThrowsWhenNothingIsConfigured()
    {
        using var provider = Build([]);
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<CosmosClient>());
    }

    [Fact]
    public void UsesConnectionStringForTheEmulator()
    {
        using var provider = Build(new() { ["Cosmos:ConnectionString"] = EmulatorConnectionString });
        using var client = provider.GetRequiredService<CosmosClient>();
        Assert.Equal(new Uri("http://localhost:8081/"), client.Endpoint);
    }

    [Fact]
    public void EndpointWinsOverConnectionString()
    {
        using var provider = Build(new()
        {
            ["Cosmos:Endpoint"] = "https://hub.documents.azure.com:443/",
            ["Cosmos:ConnectionString"] = EmulatorConnectionString,
        });
        using var client = provider.GetRequiredService<CosmosClient>();
        Assert.Equal(new Uri("https://hub.documents.azure.com:443/"), client.Endpoint);
    }

    [Fact]
    public void CreateResourcesDefaultsToTrue() =>
        Assert.True(new CosmosSettings().CreateResources);
}

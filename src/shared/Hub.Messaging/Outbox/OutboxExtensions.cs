using Hub.Common.Persistence;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hub.Messaging.Outbox;

public static class OutboxExtensions
{
    /// <summary>
    /// Runs the outbox relay for a service's Cosmos container. Registered only when Cosmos is configured, so tests and local
    /// runs without a database do not start a poller that can only fail. Requires <see cref="IEventPublisher"/>
    /// (<c>AddHubMessaging</c>).
    /// </summary>
    public static IServiceCollection AddHubOutboxRelay<TRepository>(
        this IServiceCollection services,
        IConfiguration configuration,
        Func<TRepository, Task<Container>> container,
        string partitionKeyProperty)
        where TRepository : class
    {
        var cosmos = configuration.GetSection(CosmosExtensions.SectionName).Get<CosmosSettings>();
        if (cosmos is null || (string.IsNullOrWhiteSpace(cosmos.Endpoint) && string.IsNullOrWhiteSpace(cosmos.ConnectionString)))
        {
            return services;
        }

        // Without a broker the events simply stay pending in their documents until Service Bus is configured.
        if (!configuration.GetServiceBusSettings().IsConfigured)
        {
            return services;
        }

        var options = configuration.GetSection(OutboxRelayOptions.SectionName).Get<OutboxRelayOptions>() ?? new OutboxRelayOptions();
        return services.AddHostedService(sp => new OutboxRelay(
            new CosmosOutboxSource(() => container(sp.GetRequiredService<TRepository>()), partitionKeyProperty),
            sp.GetRequiredService<IEventPublisher>(),
            options,
            sp.GetRequiredService<ILogger<OutboxRelay>>()));
    }
}

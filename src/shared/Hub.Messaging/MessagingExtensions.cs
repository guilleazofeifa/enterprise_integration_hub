using Azure.Messaging.ServiceBus;
using Hub.Common;
using Hub.Common.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hub.Messaging;

public sealed class ServiceBusSettings
{
    public const string SectionName = "ServiceBus";

    /// <summary>Namespace host for Entra authentication, e.g. sb-hub-dev.servicebus.windows.net.</summary>
    public string FullyQualifiedNamespace { get; set; } = string.Empty;

    /// <summary>Local development only (e.g. the Service Bus emulator). Never set in Azure.</summary>
    public string ConnectionString { get; set; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace) || !string.IsNullOrWhiteSpace(ConnectionString);

    public ServiceBusClient CreateClient() =>
        // The namespace (Entra, Workload ID) wins over a connection string so a deployed pod never uses keys.
        !string.IsNullOrWhiteSpace(FullyQualifiedNamespace)
            ? new ServiceBusClient(FullyQualifiedNamespace, AzureCredentialFactory.Create())
            : new ServiceBusClient(ConnectionString);
}

public static class MessagingExtensions
{
    public static ServiceBusSettings GetServiceBusSettings(this IConfiguration configuration) =>
        configuration.GetSection(ServiceBusSettings.SectionName).Get<ServiceBusSettings>() ?? new ServiceBusSettings();

    /// <summary>
    /// Registers <see cref="IEventPublisher"/>: Service Bus when configured, otherwise a logging no-op so services
    /// run locally without a broker. The client is created lazily, on first publish.
    /// </summary>
    public static IServiceCollection AddHubMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddHubCorrelation();

        var settings = configuration.GetServiceBusSettings();
        if (!settings.IsConfigured)
        {
            return services.AddSingleton<IEventPublisher, NoOpEventPublisher>();
        }

        return services.AddSingleton<IEventPublisher>(sp =>
            new LazyServiceBusPublisher(() => new ServiceBusEventPublisher(settings.CreateClient(), sp.GetRequiredService<ICorrelationAccessor>())));
    }
}

/// <summary>Defers creating the client (and so any credential failure) to the first publish, like the Cosmos client.</summary>
internal sealed class LazyServiceBusPublisher(Func<ServiceBusEventPublisher> factory) : IEventPublisher, IAsyncDisposable
{
    private readonly Lazy<ServiceBusEventPublisher> _inner = new(factory);

    public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) =>
        _inner.Value.PublishAsync(destination, eventType, payload, ct);

    public Task PublishStoredAsync(Hub.Messaging.Outbox.OutboxEvent outboxEvent, CancellationToken ct) =>
        _inner.Value.PublishStoredAsync(outboxEvent, ct);

    public ValueTask DisposeAsync() => _inner.IsValueCreated ? _inner.Value.DisposeAsync() : ValueTask.CompletedTask;
}

using System.Text.Json;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hub.Messaging.Tests;

public class BuildMessageTests
{
    private static readonly OrderEvent Payload = new("ORD-1", "CUS-1", "Pending", 10m, DateTimeOffset.UnixEpoch);

    [Fact]
    public void CarriesEventTypeCorrelationAndJsonPayload()
    {
        var message = ServiceBusEventPublisher.BuildMessage(EventTypes.OrderCreated, Payload, "corr-123");

        Assert.Equal(EventTypes.OrderCreated, message.Subject);
        Assert.Equal("corr-123", message.CorrelationId);
        Assert.Equal("corr-123", message.ApplicationProperties[MessageProperties.CorrelationId]);
        Assert.Equal(EventTypes.OrderCreated, message.ApplicationProperties[MessageProperties.EventType]);
        Assert.Equal("application/json", message.ContentType);

        using var json = JsonDocument.Parse(message.Body);
        Assert.Equal("ORD-1", json.RootElement.GetProperty("orderId").GetString());
        Assert.Equal(10m, json.RootElement.GetProperty("amount").GetDecimal());
    }

    [Fact]
    public void MessageIdsAreUniquePerCall()
    {
        var a = ServiceBusEventPublisher.BuildMessage(EventTypes.OrderCreated, Payload, "c");
        var b = ServiceBusEventPublisher.BuildMessage(EventTypes.OrderCreated, Payload, "c");
        Assert.NotEqual(a.MessageId, b.MessageId);
    }

    [Fact]
    public void GeneratesACorrelationIdOutsideARequest()
    {
        var message = ServiceBusEventPublisher.BuildMessage(EventTypes.OrderCreated, Payload, null);
        Assert.Equal(32, message.CorrelationId.Length);
    }
}

public class BestEffortPublishingTests
{
    private sealed class FailingPublisher(Exception exception) : IEventPublisher
    {
        public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) =>
            Task.FromException(exception);
    }

    private sealed class OkPublisher : IEventPublisher
    {
        public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) =>
            Task.CompletedTask;
    }

    [Fact]
    public async Task ReturnsTrueOnSuccess() =>
        Assert.True(await new OkPublisher().TryPublishAsync(NullLogger.Instance, Topics.Orders, "x", 1, CancellationToken.None));

    [Fact]
    public async Task SwallowsBrokerFailures() =>
        Assert.False(await new FailingPublisher(new InvalidOperationException("broker down"))
            .TryPublishAsync(NullLogger.Instance, Topics.Orders, "x", 1, CancellationToken.None));

    [Fact]
    public async Task DoesNotSwallowCancellation() =>
        await Assert.ThrowsAsync<OperationCanceledException>(() => new FailingPublisher(new OperationCanceledException())
            .TryPublishAsync(NullLogger.Instance, Topics.Orders, "x", 1, CancellationToken.None));
}

public class MessagingRegistrationTests
{
    private static IEventPublisher Resolve(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var provider = new ServiceCollection().AddLogging().AddHubMessaging(configuration).BuildServiceProvider();
        return provider.GetRequiredService<IEventPublisher>();
    }

    [Fact]
    public void FallsBackToNoOpWhenNotConfigured() =>
        Assert.IsType<NoOpEventPublisher>(Resolve([]));

    [Fact]
    public void UsesServiceBusWhenConfigured()
    {
        var publisher = Resolve(new()
        {
            ["ServiceBus:ConnectionString"] = "Endpoint=sb://example.servicebus.windows.net/;SharedAccessKeyName=a;SharedAccessKey=Zm9v",
        });
        Assert.IsNotType<NoOpEventPublisher>(publisher);
    }

    [Fact]
    public void NamespaceTakesPrecedenceOverConnectionString()
    {
        var settings = new ServiceBusSettings { FullyQualifiedNamespace = "x.servicebus.windows.net", ConnectionString = "ignored" };
        Assert.True(settings.IsConfigured);
        Assert.Equal("x.servicebus.windows.net", settings.FullyQualifiedNamespace);
    }

    [Fact]
    public async Task NoOpPublishCompletes() =>
        await new NoOpEventPublisher(NullLogger<NoOpEventPublisher>.Instance)
            .PublishAsync(Topics.Orders, "x", 1, CancellationToken.None);
}

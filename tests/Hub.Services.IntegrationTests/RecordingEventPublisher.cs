using System.Collections.Concurrent;
using Hub.Messaging;

namespace Hub.Services.IntegrationTests;

/// <summary>Test double for the broker: records what a service published, or fails on demand.</summary>
public sealed class RecordingEventPublisher : IEventPublisher
{
    private readonly ConcurrentQueue<Published> _published = new();

    public bool Fail { get; set; }

    public IReadOnlyList<Published> Events => [.. _published];

    public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct)
    {
        if (Fail)
        {
            throw new InvalidOperationException("broker down");
        }

        _published.Enqueue(new Published(destination, eventType, payload!));
        return Task.CompletedTask;
    }

    public sealed record Published(string Destination, string EventType, object Payload);
}

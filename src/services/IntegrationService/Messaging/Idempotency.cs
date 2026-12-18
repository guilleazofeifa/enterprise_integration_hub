using System.Collections.Concurrent;
using System.Net;
using Hub.Common.Persistence;
using IntegrationService.Erp;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;

namespace IntegrationService.Messaging;

public enum ClaimResult
{
    /// <summary>This caller now owns the message and must handle it.</summary>
    Claimed,

    /// <summary>Already handled successfully: skip.</summary>
    Completed,

    /// <summary>Another consumer is handling it right now (or crashed while doing so; the claim expires).</summary>
    InProgress,
}

/// <summary>Remembers which message ids were handled (ProcessedMessages, PLAN.md section 14).</summary>
public interface IProcessedMessageStore
{
    /// <summary>Atomically claims the id. Only one caller gets <see cref="ClaimResult.Claimed"/>.</summary>
    Task<ClaimResult> TryClaimAsync(string messageId, CancellationToken ct);

    Task CompleteAsync(string messageId, CancellationToken ct);

    /// <summary>Gives the claim up after a failed attempt so the redelivery can handle the message.</summary>
    Task ReleaseAsync(string messageId, CancellationToken ct);
}

/// <summary>
/// Service Bus is at-least-once and several outbox relays can publish the same event, so one message id can arrive twice, even
/// concurrently. The id is claimed before handling, so only one consumer calls the ERP. A failed handling releases the claim
/// (the redelivery retries); a crash leaves it until it expires; a concurrent duplicate is retried later instead of dropped.
/// </summary>
public sealed partial class IdempotentIntegrationHandler(IIntegrationHandler inner, IProcessedMessageStore store, ILogger<IdempotentIntegrationHandler> logger) : IIntegrationHandler
{
    public async Task HandleAsync(IntegrationMessage message, CancellationToken ct)
    {
        switch (await store.TryClaimAsync(message.MessageId, ct))
        {
            case ClaimResult.Completed:
                LogDuplicate(message.EventType, message.MessageId);
                return;
            case ClaimResult.InProgress:
                // Not "done": if the other consumer fails or dies the message must still be handled, so let Service Bus redeliver.
                throw new TransientIntegrationException($"Message {message.MessageId} is being handled by another consumer.");
        }

        try
        {
            await inner.HandleAsync(message, ct);
        }
#pragma warning disable CA1031 // Release the claim for any failure, then let the original exception flow to the retry/dead-letter logic.
        catch
#pragma warning restore CA1031
        {
            await store.ReleaseAsync(message.MessageId, CancellationToken.None);
            throw;
        }

        await CompleteAsync(message);
    }

    /// <summary>
    /// The handler already succeeded (the ERP has the order). Failing the message now because the bookkeeping write failed would redeliver
    /// it into its own "processing" claim until the broker dead-letters work that is done, with a false alert. So retry briefly, and if the
    /// store stays down log it and carry on: the claim expires, and a replay is harmless because the ERP upsert is idempotent.
    /// </summary>
    private async Task CompleteAsync(IntegrationMessage message)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await store.CompleteAsync(message.MessageId, CancellationToken.None);
                return;
            }
#pragma warning disable CA1031 // Bookkeeping must not fail a message that was handled.
            catch (Exception e)
#pragma warning restore CA1031
            {
                if (attempt >= CompleteAttempts)
                {
                    LogCompleteFailed(e, message.EventType, message.MessageId);
                    return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(CompleteRetryDelayMs * attempt), CancellationToken.None);
            }
        }
    }

    private const int CompleteAttempts = 3;
    private const int CompleteRetryDelayMs = 100;

    [LoggerMessage(Level = LogLevel.Error, Message = "Handled {EventType} (message {MessageId}) but could not record it as completed; a redelivery will repeat the (idempotent) work.")]
    private partial void LogCompleteFailed(Exception exception, string eventType, string messageId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Ignoring already processed {EventType} (message {MessageId}).")]
    private partial void LogDuplicate(string eventType, string messageId);
}

/// <summary>Local development and tests (no Cosmos): remembers ids for the life of the process.</summary>
public sealed class InMemoryProcessedMessageStore : IProcessedMessageStore
{
    private readonly ConcurrentDictionary<string, bool> _ids = new(); // value: completed

    public Task<ClaimResult> TryClaimAsync(string messageId, CancellationToken ct) =>
        Task.FromResult(_ids.TryAdd(messageId, false)
            ? ClaimResult.Claimed
            : _ids.TryGetValue(messageId, out var completed) && completed ? ClaimResult.Completed : ClaimResult.InProgress);

    public Task CompleteAsync(string messageId, CancellationToken ct)
    {
        _ids[messageId] = true;
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string messageId, CancellationToken ct)
    {
        _ids.TryRemove(messageId, out _);
        return Task.CompletedTask;
    }
}

/// <summary>
/// ProcessedMessages container, partitioned by /messageId. A claim is created with a short expiry (covers a crashed consumer) and
/// extended to <see cref="Retention"/> when the message completes, so the container does not grow forever.
/// </summary>
public sealed class CosmosProcessedMessageStore : IProcessedMessageStore
{
    public const string ContainerName = "ProcessedMessages";

    /// <summary>Longer than the topic's message TTL (14 days by default): older messages no longer exist anyway.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromDays(15);

    /// <summary>
    /// How long a claim blocks others if its owner crashed. Longer than the longest a message can legitimately be held
    /// (lock renewal budget, see <c>ErpResilienceOptions.MaxHoldDuration</c>).
    /// </summary>
    public static readonly TimeSpan MinimumClaimLease = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A handler must not outlive its claim, or a redelivery could claim the same message while it is still calling the ERP. So the lease is the
    /// longest a message can be held (<see cref="ErpResilienceOptions.MaxHoldDuration"/>), plus the time it may queue behind the probation
    /// probes of the other concurrent handlers, plus a margin; never less than <see cref="MinimumClaimLease"/>.
    /// </summary>
    public static TimeSpan ClaimLeaseFor(ErpResilienceOptions options) =>
        TimeSpan.FromTicks(Math.Max(
            MinimumClaimLease.Ticks,
            (options.MaxHoldDuration(ResilientMessageProcessor.CircuitWaitLimit)
                + options.WorstCaseCallDuration * IntegrationQueueConsumer.MaxConcurrentCalls
                + TimeSpan.FromMinutes(5)).Ticks));

    private readonly TimeSpan _claimLease;
    private readonly CosmosClient _client;
    private readonly string _database;
    private readonly bool _createResources;
    private readonly Lazy<Task<Container>> _container;

    public CosmosProcessedMessageStore(CosmosClient client, IOptions<CosmosSettings> settings, ErpResilienceOptions resilience)
    {
        _client = client;
        _claimLease = ClaimLeaseFor(resilience);
        _database = settings.Value.Database;
        _createResources = settings.Value.CreateResources;
        _container = new Lazy<Task<Container>>(EnsureContainerAsync);
    }

    public async Task<ClaimResult> TryClaimAsync(string messageId, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            await container.CreateItemAsync(Entry(messageId, "processing", _claimLease), new PartitionKey(messageId), cancellationToken: ct);
            return ClaimResult.Claimed;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.Conflict)
        {
            using var response = await container.ReadItemStreamAsync(messageId, new PartitionKey(messageId), cancellationToken: ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                // The claim expired between the create and the read: ask again.
                return await TryClaimAsync(messageId, ct);
            }

            response.EnsureSuccessStatusCode();
            using var json = await System.Text.Json.JsonDocument.ParseAsync(response.Content, cancellationToken: ct);
            return json.RootElement.TryGetProperty("state", out var state) && state.GetString() == "completed"
                ? ClaimResult.Completed
                : ClaimResult.InProgress;
        }
    }

    public async Task CompleteAsync(string messageId, CancellationToken ct)
    {
        var container = await _container.Value;
        await container.UpsertItemAsync(Entry(messageId, "completed", Retention), new PartitionKey(messageId), cancellationToken: ct);
    }

    public async Task ReleaseAsync(string messageId, CancellationToken ct)
    {
        var container = await _container.Value;
        try
        {
            await container.DeleteItemAsync<object>(messageId, new PartitionKey(messageId), cancellationToken: ct);
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Already expired: nothing to release.
        }
    }

    private static ProcessedMessage Entry(string messageId, string state, TimeSpan ttl) =>
        new(messageId, messageId, state, DateTimeOffset.UtcNow, (int)ttl.TotalSeconds);

    private async Task<Container> EnsureContainerAsync()
    {
        if (!_createResources)
        {
            return _client.GetContainer(_database, ContainerName);
        }

        var database = await _client.CreateDatabaseIfNotExistsAsync(_database);
        var properties = new ContainerProperties(ContainerName, "/messageId") { DefaultTimeToLive = -1 }; // -1: per-item ttl
        return (await database.Database.CreateContainerIfNotExistsAsync(properties)).Container;
    }

    private sealed record ProcessedMessage(string Id, string MessageId, string State, DateTimeOffset ProcessedAt, int Ttl);
}

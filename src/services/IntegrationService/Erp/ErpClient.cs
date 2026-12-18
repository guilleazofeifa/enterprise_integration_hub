using System.Net;
using System.Net.Http.Json;
using Hub.Common;
using Hub.Common.Observability;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace IntegrationService.Erp;

/// <param name="OccurredAt">When the change happened at the source; the ERP ignores anything older than it already holds.</param>
public sealed record ErpOrderRequest(string CustomerId, string Status, decimal Amount, DateTimeOffset OccurredAt);

/// <summary>The ERP is unreachable, slow or failing: retrying later may succeed (Sprint 8 adds backoff and a circuit breaker).</summary>
public class TransientIntegrationException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The circuit breaker is open: the ERP has been failing, so calls fail fast without touching it. Callers should wait
/// <see cref="RetryAfter"/> instead of burning delivery attempts on a dependency known to be down.
/// </summary>
public sealed class CircuitOpenException(TimeSpan retryAfter, Exception? inner = null)
    : TransientIntegrationException($"ERP circuit is open; retry in {retryAfter.TotalSeconds:0}s.", inner)
{
    public TimeSpan RetryAfter { get; } = retryAfter;
}

/// <summary>The request can never succeed as sent (invalid payload, unknown event type): retrying is pointless, so it is dead-lettered.</summary>
public sealed class PermanentIntegrationException(string message, Exception? inner = null) : Exception(message, inner);

public interface IErpClient
{
    /// <summary>Idempotent upsert of an order in the ERP (PUT by order id), safe to replay on redelivery.</summary>
    Task SyncOrderAsync(string orderId, ErpOrderRequest request, string correlationId, CancellationToken ct);
}

public sealed class ErpClient(IHttpClientFactory httpClientFactory, ErpResilienceOptions resilience, ErpCircuitState? circuit = null) : IErpClient
{
    public const string HttpClientName = "erp";

    // Only responses that say "this request is wrong" are permanent. Auth, routing and conflict errors (401, 403, 404,
    // 409, 423...) usually come from a temporary misconfiguration or an outage upstream, so they are retried instead of
    // being dead-lettered in bulk.
    private static readonly HashSet<HttpStatusCode> PermanentStatuses =
    [
        HttpStatusCode.BadRequest,
        HttpStatusCode.RequestEntityTooLarge,
        HttpStatusCode.UnsupportedMediaType,
        HttpStatusCode.UnprocessableEntity,
    ];

    /// <summary>
    /// How long until the breaker lets a probe through: what is left of the break, not a whole new one (a message arriving with 2 s left must
    /// not wait 30 s and spend one of its few pauses). Never longer than BreakDuration, and a short floor so it is not retried in a tight loop.
    /// </summary>
    private TimeSpan RetryAfterOf()
    {
        var remaining = circuit?.Remaining ?? resilience.BreakDuration;
        return TimeSpan.FromTicks(Math.Min(resilience.BreakDuration.Ticks, Math.Max(MinimumRetryAfter.Ticks, remaining.Ticks)));
    }

    private static readonly TimeSpan MinimumRetryAfter = TimeSpan.FromSeconds(1);

    public async Task SyncOrderAsync(string orderId, ErpOrderRequest request, string correlationId, CancellationToken ct)
    {
        var client = httpClientFactory.CreateClient(HttpClientName);
        using var message = new HttpRequestMessage(HttpMethod.Put, new Uri($"erp/orders/{Uri.EscapeDataString(orderId)}", UriKind.Relative))
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add(CorrelationId.HeaderName, correlationId);
        message.Options.Set(HubTelemetry.BackendOption, "erp"); // dashboards and alerts find ERP calls by this tag, not by host name

        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(message, ct);
        }
        catch (BrokenCircuitException e)
        {
            // The circuit stays open for BreakDuration from when it opened, then lets one probe call through.
            throw new CircuitOpenException(RetryAfterOf(), e);
        }
        catch (TimeoutRejectedException e)
        {
            throw new TransientIntegrationException("ERP request timed out.", e);
        }
        catch (HttpRequestException e)
        {
            throw new TransientIntegrationException($"ERP unreachable: {e.Message}", e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TransientIntegrationException("ERP request timed out.", e);
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
            {
                return;
            }

            var status = response.StatusCode;
            var text = $"ERP returned {(int)status} {status} for order {orderId}.";
            throw PermanentStatuses.Contains(status) ? new PermanentIntegrationException(text) : new TransientIntegrationException(text);
        }
    }
}

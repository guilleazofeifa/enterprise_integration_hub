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

public sealed class ErpClient(IHttpClientFactory httpClientFactory, ErpResilienceOptions resilience) : IErpClient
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
            // The circuit stays open for BreakDuration, then lets one probe call through.
            throw new CircuitOpenException(resilience.BreakDuration, e);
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

using System.Net;
using System.Net.Http.Json;
using Azure.Core;

namespace CallbackFunction.Callbacks;

public enum OrderUpdateOutcome
{
    /// <summary>The order has the requested status (also when it already had it).</summary>
    Applied,

    NotFound,

    /// <summary>The order is already in a different final state.</summary>
    Conflict,

    /// <summary>The Order Service refused the request (validation, or this function's credentials): retrying the same call will not help.</summary>
    Rejected,

    /// <summary>The Order Service is unreachable or failing: the sender should try again later.</summary>
    Unavailable,
}

public interface IOrderServiceClient
{
    Task<OrderUpdateOutcome> UpdateStatusAsync(string orderId, string customerId, string status, string correlationId, CancellationToken ct);
}

/// <summary>Forwards ERP outcomes to the Order Service (the only place that owns order state).</summary>
public sealed partial class OrderServiceClient(HttpClient http, ILogger<OrderServiceClient> logger) : IOrderServiceClient
{
    public const string HttpClientName = "order-service";

    public async Task<OrderUpdateOutcome> UpdateStatusAsync(string orderId, string customerId, string status, string correlationId, CancellationToken ct)
    {
        var outcome = await SendOnceAsync(orderId, customerId, status, correlationId, ct);

        // A 409 is either a real conflict (the order is final with another status) or two copies of the same callback racing:
        // the loser is told "modified concurrently". Asking again tells them apart, because a repeated final status now answers 200.
        return outcome == OrderUpdateOutcome.Conflict
            ? await SendOnceAsync(orderId, customerId, status, correlationId, ct)
            : outcome;
    }

    private async Task<OrderUpdateOutcome> SendOnceAsync(string orderId, string customerId, string status, string correlationId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, $"orders/{Uri.EscapeDataString(orderId)}")
        {
            Content = JsonContent.Create(new { customerId, status }),
        };
        request.Headers.TryAddWithoutValidation("X-Correlation-Id", correlationId);

        try
        {
            using var response = await http.SendAsync(request, ct);
            var outcome = response.StatusCode switch
            {
                HttpStatusCode.NotFound => OrderUpdateOutcome.NotFound,
                HttpStatusCode.Conflict => OrderUpdateOutcome.Conflict,
                HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => OrderUpdateOutcome.Unavailable,
                >= HttpStatusCode.InternalServerError => OrderUpdateOutcome.Unavailable,
                _ when response.IsSuccessStatusCode => OrderUpdateOutcome.Applied,
                _ => OrderUpdateOutcome.Rejected,
            };

            if (outcome == OrderUpdateOutcome.Rejected)
            {
                LogRejected(orderId, (int)response.StatusCode);
            }

            return outcome;
        }
        catch (HttpRequestException e)
        {
            LogUnavailable(orderId, e);
            return OrderUpdateOutcome.Unavailable;
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            LogUnavailable(orderId, e); // the client's own timeout, not the caller giving up
            return OrderUpdateOutcome.Unavailable;
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Order Service rejected the callback for {OrderId} with status {StatusCode}. Check this function's token and that its identity has the Operator app role of the EIH API.")]
    private partial void LogRejected(string orderId, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Order Service unreachable while applying the callback for {OrderId}.")]
    private partial void LogUnavailable(string orderId, Exception exception);
}

/// <summary>Adds an Entra ID bearer token for the Order Service (workload identity in AKS, developer login locally).</summary>
public sealed class BearerTokenHandler(TokenCredential credential, string scope) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(new TokenRequestContext([scope]), cancellationToken);
        request.Headers.Authorization = new("Bearer", token.Token);
        return await base.SendAsync(request, cancellationToken);
    }
}

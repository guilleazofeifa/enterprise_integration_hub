using System.Text.Json;
using Hub.Common.Security;

namespace ErpMock.Erp;

/// <summary>What the real ERP would POST to the callback URL when it finishes processing an order.</summary>
public sealed record ErpCallbackPayload(string EventId, string OrderId, string CustomerId, string Status, DateTimeOffset OccurredAt);

public sealed record CallbackRequest(string? Status);

public sealed class CallbackSettings
{
    public const string SectionName = "Callback";

    /// <summary>Where webhooks are sent (the Callback Function). Empty: the hook is disabled.</summary>
    public string? Url { get; set; }

    public string? SigningSecret { get; set; }
}

public static class ErpCallbackEndpoints
{
    public const string HttpClientName = "callback";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapErpCallbackEndpoints(this IEndpointRouteBuilder app)
    {
        // Test hook (a mock only): "the ERP finished this order, tell the hub". Sends a signed webhook.
        app.MapPost("/erp/orders/{orderId}/callback", SendAsync);
        return app;
    }

    private static async Task<IResult> SendAsync(
        string orderId, CallbackRequest request, ErpStore store, CallbackSettings settings,
        IHttpClientFactory clients, TimeProvider time, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.SigningSecret))
        {
            return Results.Problem("Callback:Url and Callback:SigningSecret must be configured.", statusCode: StatusCodes.Status409Conflict);
        }

        if (request.Status is not ("Completed" or "Failed"))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Status must be Completed or Failed."] });
        }

        if (store.Get(orderId) is not { } order)
        {
            return Results.NotFound();
        }

        var payload = new ErpCallbackPayload(Guid.NewGuid().ToString("N"), order.OrderId, order.CustomerId, request.Status, time.GetUtcNow());
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var timestamp = time.GetUtcNow().ToUnixTimeSeconds();

        using var message = new HttpRequestMessage(HttpMethod.Post, settings.Url) { Content = new ByteArrayContent(body) };
        message.Content.Headers.ContentType = new("application/json");
        message.Headers.Add(WebhookSignature.TimestampHeader, timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        message.Headers.Add(WebhookSignature.SignatureHeader, WebhookSignature.Sign(settings.SigningSecret, timestamp, body));

        using var response = await clients.CreateClient(HttpClientName).SendAsync(message, ct);
        return Results.Json(new { payload.EventId, receiverStatus = (int)response.StatusCode }, statusCode: StatusCodes.Status202Accepted);
    }
}

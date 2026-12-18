using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Hub.Common.Security;

namespace CallbackFunction.Callbacks;

public sealed record CallbackResult(int StatusCode, string Code, string Message, int? RetryAfterSeconds = null);

/// <summary>Webhook body sent by the ERP.</summary>
public sealed record ErpCallback(string? EventId, string? OrderId, string? CustomerId, string? Status, DateTimeOffset? OccurredAt);

/// <summary>
/// Callback Pattern (PLAN.md section 16/17): receive the ERP's webhook, validate it and forward it. No business logic lives
/// here: the Order Service decides what an update means. Safe against duplicates because the Order Service treats a
/// repeated final status as a no-op.
/// </summary>
public sealed partial class ErpCallbackHandler(CallbackOptions options, IOrderServiceClient orders, TimeProvider time, ILogger<ErpCallbackHandler> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Regex Identifier = IdentifierPattern();
    private static readonly string[] FinalStatuses = ["Completed", "Failed"];

    public async Task<CallbackResult> HandleAsync(
        ReadOnlyMemory<byte> body, string? timestampHeader, string? signatureHeader, string? correlationId, CancellationToken ct)
    {
        if (body.Length > options.MaxBodyBytes)
        {
            return new(StatusCodes.Status413PayloadTooLarge, "too_large", "Request body is too large.");
        }

        if (!long.TryParse(timestampHeader, NumberStyles.None, CultureInfo.InvariantCulture, out var timestamp))
        {
            return Unauthorized();
        }

        // Compare as plain seconds: converting an arbitrary caller-supplied number to a date would throw for huge values.
        var skewSeconds = Math.Abs(time.GetUtcNow().ToUnixTimeSeconds() - timestamp);
        if (skewSeconds > options.MaxClockSkew.TotalSeconds)
        {
            LogRejected("stale timestamp");
            return Unauthorized();
        }

        if (!HasValidSignature(timestamp, body.Span, signatureHeader))
        {
            LogRejected("bad signature");
            return Unauthorized();
        }

        ErpCallback? callback;
        try
        {
            callback = JsonSerializer.Deserialize<ErpCallback>(body.Span, Json);
        }
        catch (JsonException)
        {
            return Invalid("Body must be valid JSON.");
        }

        if (callback is null || !IsValidIdentifier(callback.EventId) || !IsValidIdentifier(callback.OrderId) || !IsValidIdentifier(callback.CustomerId))
        {
            return Invalid("eventId, orderId and customerId are required (letters, digits, '-' and '_', up to 64 characters).");
        }

        if (callback.Status is null || !FinalStatuses.Contains(callback.Status, StringComparer.Ordinal))
        {
            return Invalid("status must be Completed or Failed.");
        }

        var outcome = await orders.UpdateStatusAsync(
            callback.OrderId!, callback.CustomerId!, callback.Status, IsValidIdentifier(correlationId) ? correlationId! : callback.EventId!, ct);
        LogHandled(callback.EventId!, callback.OrderId!, callback.Status, outcome);

        return outcome switch
        {
            OrderUpdateOutcome.Applied => new(StatusCodes.Status200OK, "applied", "Order updated."),
            OrderUpdateOutcome.NotFound => new(StatusCodes.Status404NotFound, "order_not_found", "Unknown order."),
            OrderUpdateOutcome.Conflict => new(StatusCodes.Status409Conflict, "order_final", "The order is already in a different final state."),
            OrderUpdateOutcome.Unavailable => new(StatusCodes.Status503ServiceUnavailable, "unavailable", "Temporarily unavailable; retry.", 30),
            _ => new(StatusCodes.Status502BadGateway, "forward_failed", "The callback could not be forwarded; retry later."),
        };
    }

    private bool HasValidSignature(long timestamp, ReadOnlySpan<byte> body, string? signature) =>
        WebhookSignature.IsValid(options.SigningSecret, timestamp, body, signature)
        || (!string.IsNullOrEmpty(options.PreviousSigningSecret) && WebhookSignature.IsValid(options.PreviousSigningSecret, timestamp, body, signature));

    private static bool IsValidIdentifier(string? value) => value is not null && Identifier.IsMatch(value);

    // One answer for every authentication failure, so a probe learns nothing about which check failed.
    private static CallbackResult Unauthorized() => new(StatusCodes.Status401Unauthorized, "unauthorized", "Invalid signature.");

    private static CallbackResult Invalid(string message) => new(StatusCodes.Status400BadRequest, "invalid_payload", message);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex IdentifierPattern();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Rejected callback: {Reason}.")]
    private partial void LogRejected(string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Callback {EventId} for order {OrderId} ({Status}): {Outcome}.")]
    private partial void LogHandled(string eventId, string orderId, string status, OrderUpdateOutcome outcome);
}

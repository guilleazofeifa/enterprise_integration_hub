using System.Security.Cryptography;
using System.Text;

namespace Hub.Common.Security;

/// <summary>
/// HMAC-SHA256 signature for webhooks (Callback Pattern). The signed text is <c>{timestamp}.{raw body}</c>, so a captured
/// request cannot be replayed later (the receiver rejects old timestamps) or reused with another body.
/// </summary>
public static class WebhookSignature
{
    public const string TimestampHeader = "X-Hub-Timestamp";
    public const string SignatureHeader = "X-Hub-Signature";
    private const string Prefix = "sha256=";

    public static string Sign(string secret, long unixSeconds, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.ASCII.GetBytes($"{unixSeconds}.");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        return Prefix + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message));
    }

    /// <summary>Constant-time comparison; false for a missing or malformed signature.</summary>
    public static bool IsValid(string secret, long unixSeconds, ReadOnlySpan<byte> body, string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return false;
        }

        var expected = Encoding.ASCII.GetBytes(Sign(secret, unixSeconds, body));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(signature.Trim()));
    }
}

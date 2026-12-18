namespace CallbackFunction.Callbacks;

public sealed class CallbackOptions
{
    public const string SectionName = "Callback";

    /// <summary>Shared secret the ERP signs webhooks with (Key Vault in Azure).</summary>
    public string SigningSecret { get; set; } = string.Empty;

    /// <summary>Accepted too while the secret is rotated: set the new one in <see cref="SigningSecret"/>, keep the old here until the ERP switches.</summary>
    public string? PreviousSigningSecret { get; set; }

    /// <summary>Webhooks with a timestamp further from now than this are rejected (replay protection).</summary>
    public TimeSpan MaxClockSkew { get; set; } = TimeSpan.FromMinutes(5);

    public int MaxBodyBytes { get; set; } = 64 * 1024;

    public void Validate()
    {
        if (SigningSecret.Length < 32)
        {
            throw new ArgumentOutOfRangeException(nameof(SigningSecret), "Callback:SigningSecret must be at least 32 characters.");
        }

        if (PreviousSigningSecret is { Length: > 0 and < 32 })
        {
            throw new ArgumentOutOfRangeException(nameof(PreviousSigningSecret), "Callback:PreviousSigningSecret must be at least 32 characters when set.");
        }

        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(MaxClockSkew, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxBodyBytes, 1024);
    }
}

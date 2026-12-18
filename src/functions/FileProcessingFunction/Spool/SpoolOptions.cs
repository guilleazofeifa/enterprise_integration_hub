namespace FileProcessingFunction.Spool;

public sealed class SpoolOptions
{
    public const string SectionName = "Spool";

    public const string IncomingContainer = "incoming";
    public const string OutgoingContainer = "outgoing";

    /// <summary>Larger files are rejected without being read into memory (the spool is for batches, not bulk loads).</summary>
    public int MaxFileBytes { get; set; } = 5 * 1024 * 1024;

    public int MaxRows { get; set; } = 10_000;

    /// <summary>Parallel sends to Service Bus.</summary>
    public int PublishConcurrency { get; set; } = 8;

    public void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxFileBytes, 1024);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxRows, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(PublishConcurrency, 1);
    }
}

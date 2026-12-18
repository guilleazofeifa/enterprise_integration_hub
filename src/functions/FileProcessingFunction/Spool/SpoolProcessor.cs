using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Hub.Messaging.Outbox;

namespace FileProcessingFunction.Spool;

public enum FileOutcome
{
    /// <summary>Every row was sent.</summary>
    Processed,

    /// <summary>Some rows were sent, others were refused (see the result file).</summary>
    PartiallyProcessed,

    /// <summary>Nothing was sent: the file as a whole is unusable, or none of its rows was valid.</summary>
    Rejected,
}

public sealed record FileResult(
    string File, string Sha256, DateTimeOffset ProcessedAt, FileOutcome Outcome, int Sent, int Refused, string? FileError, IReadOnlyList<RowError> Errors);

/// <summary>Where spool files live. Implemented over Blob Storage; faked in tests.</summary>
public interface ISpoolStore
{
    Task WriteResultAsync(string resultName, byte[] json, CancellationToken ct);

    /// <summary>Moves the original (as stored, never re-uploaded) to <c>outgoing/{folder}/{sha}/{name}</c> and removes it from <c>incoming</c>.</summary>
    Task ArchiveAsync(string name, string folder, string sha, CancellationToken ct);
}

/// <summary>
/// Spool Pattern: a legacy system drops a file; the file is read once, every valid row becomes an order event for the
/// Integration Service (queue), and the outcome is written next to it. Safe to run twice for the same file: message ids come from
/// a hash of the file name and content plus the line number, so duplicates are dropped by the broker (10-minute window) and, after that,
/// by the consumer's idempotency check, which is the real guard.
/// </summary>
public sealed partial class SpoolProcessor(SpoolOptions options, ISpoolStore store, IEventPublisher publisher, TimeProvider time, ILogger<SpoolProcessor> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
    private static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);

    public async Task<FileResult> ProcessAsync(string name, Stream content, DateTimeOffset modifiedAt, CancellationToken ct)
    {
        var (bytes, tooLarge) = await ReadAsync(content, ct);
        // Name and content together: two files with the same bytes but different names are different deliveries (their rows must not be
        // mistaken for duplicates of each other), while the same file dropped again is still recognised. For an oversize file the hash
        // covers what was read before giving up, so two different oversize files do not overwrite each other's result and archive.
        var sha = Convert.ToHexStringLower(SHA256.HashData([.. Encoding.UTF8.GetBytes(name), 0, .. bytes]))[..16];

        var parsed = tooLarge
            ? new ParsedFile([], [], $"The file is larger than {options.MaxFileBytes} bytes.")
            : !name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                ? new ParsedFile([], [], "Only .csv files are accepted.")
                : OrderFileParser.Parse(bytes, modifiedAt, options.MaxRows);

        if (parsed.FileError is null)
        {
            await PublishAsync(parsed.Rows, sha, ct);
        }

        // No valid row at all is a failed delivery, not a partial one: it belongs with the rejected files.
        var outcome = parsed.FileError is not null || parsed.Rows.Count == 0 ? FileOutcome.Rejected
            : parsed.Errors.Count > 0 ? FileOutcome.PartiallyProcessed
            : FileOutcome.Processed;
        var result = new FileResult(name, sha, time.GetUtcNow(), outcome, parsed.FileError is null ? parsed.Rows.Count : 0, parsed.Errors.Count, parsed.FileError, parsed.Errors);

        // Result first, then move the file: a crash in between replays the file, which is harmless (see class summary).
        await store.WriteResultAsync($"{name}.{sha}.result.json", JsonSerializer.SerializeToUtf8Bytes(result, Json), ct);
        await store.ArchiveAsync(name, outcome == FileOutcome.Rejected ? "rejected" : "processed", sha, ct);
        LogProcessed(name, outcome, result.Sent, result.Refused);
        return result;
    }

    private async Task PublishAsync(IReadOnlyList<ParsedRow> rows, string sha, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await Parallel.ForEachAsync(rows, new ParallelOptions { MaxDegreeOfParallelism = options.PublishConcurrency, CancellationToken = ct }, async (row, token) =>
        {
            var e = new OutboxEvent($"{sha}-{row.Line}", Queues.Integration, EventTypeFor(row.Order.Status), $"file-{sha}", now,
                JsonSerializer.SerializeToElement(row.Order, Compact));
            await publisher.PublishStoredAsync(e, token);
        });
    }

    /// <summary>A pending order in a legacy file is new to the hub; finished orders carry their outcome.</summary>
    internal static string EventTypeFor(string status) => status switch
    {
        "Completed" => EventTypes.OrderCompleted,
        "Failed" => EventTypes.OrderFailed,
        _ => EventTypes.OrderCreated,
    };

    private async Task<(byte[] Bytes, bool TooLarge)> ReadAsync(Stream content, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await content.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > options.MaxFileBytes)
            {
                // Keep up to the limit (never more) so the file can be told apart from other oversize files by its first bytes.
                buffer.Write(chunk, 0, (int)(options.MaxFileBytes - buffer.Length));
                return (buffer.ToArray(), true);
            }

            buffer.Write(chunk, 0, read);
        }

        return (buffer.ToArray(), false);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Spool file {Name}: {Outcome} ({Sent} sent, {Refused} refused).")]
    private partial void LogProcessed(string name, FileOutcome outcome, int sent, int refused);
}

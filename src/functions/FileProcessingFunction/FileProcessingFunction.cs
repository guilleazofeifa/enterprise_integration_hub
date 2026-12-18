using Azure.Storage.Blobs;
using FileProcessingFunction.Spool;
using Microsoft.Azure.Functions.Worker;

namespace FileProcessingFunction;

/// <summary>
/// Blob trigger on <c>incoming</c> (Spool Pattern). A thin wrapper: all behaviour is in <see cref="SpoolProcessor"/>. If it throws
/// (broker down, storage error) the runtime retries the blob and, after five attempts, parks it on the poison queue; the file stays
/// in <c>incoming</c> untouched.
/// </summary>
public sealed class FileProcessingFunction(SpoolProcessor processor)
{
    [Function("ProcessIncomingFile")]
    public async Task RunAsync(
        [BlobTrigger($"{SpoolOptions.IncomingContainer}/{{name}}", Connection = "IncomingStorage")] BlobClient blob,
        CancellationToken ct)
    {
        var properties = await blob.GetPropertiesAsync(cancellationToken: ct);
        await using var content = await blob.OpenReadAsync(cancellationToken: ct);
        await processor.ProcessAsync(blob.Name, content, properties.Value.LastModified, ct);
    }
}

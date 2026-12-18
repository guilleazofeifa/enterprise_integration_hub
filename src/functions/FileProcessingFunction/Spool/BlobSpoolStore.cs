using Azure.Storage.Blobs;

namespace FileProcessingFunction.Spool;

/// <summary>Blob Storage side of the spool: containers <c>incoming</c> (legacy drop zone) and <c>outgoing</c> (results and archive).</summary>
public sealed class BlobSpoolStore(BlobServiceClient service) : ISpoolStore
{
    public async Task WriteResultAsync(string resultName, byte[] json, CancellationToken ct)
    {
        var outgoing = service.GetBlobContainerClient(SpoolOptions.OutgoingContainer);
        await outgoing.CreateIfNotExistsAsync(cancellationToken: ct);
        await outgoing.GetBlobClient(resultName).UploadAsync(BinaryData.FromBytes(json), overwrite: true, ct);
    }

    public async Task ArchiveAsync(string name, string folder, string sha, CancellationToken ct)
    {
        var source = service.GetBlobContainerClient(SpoolOptions.IncomingContainer).GetBlobClient(name);
        var outgoing = service.GetBlobContainerClient(SpoolOptions.OutgoingContainer);
        await outgoing.CreateIfNotExistsAsync(cancellationToken: ct);

        // Server-side copy: the bytes are never re-uploaded, so the archive is exactly what the legacy system sent. It authorises the
        // source with this client's own credentials, so both containers must be in the same storage account (ADR-007).
        var copy = await outgoing.GetBlobClient($"{folder}/{sha}/{name}").StartCopyFromUriAsync(source.Uri, cancellationToken: ct);
        await copy.WaitForCompletionAsync(ct);
        await source.DeleteIfExistsAsync(cancellationToken: ct);
    }
}

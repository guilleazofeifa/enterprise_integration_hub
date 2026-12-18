extern alias ErpMockSvc;
extern alias FileFn;
extern alias IntegrationSvc;

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FileFn::FileProcessingFunction.Spool;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using IntegrationSvc::IntegrationService.Erp;
using IntegrationSvc::IntegrationService.Messaging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hub.Services.IntegrationTests;

public class OrderFileParserTests
{
    private static readonly DateTimeOffset Modified = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);

    private static ParsedFile Parse(string csv, int maxRows = 100) =>
        OrderFileParser.Parse(Encoding.UTF8.GetBytes(csv), Modified, maxRows);

    [Fact]
    public void ValidRowsBecomeOrderEventsWithTheFileTimeWhenNoOccurredAt()
    {
        var file = Parse("orderId,customerId,status,amount\nORD-1,CUS-1,Pending,10.50\nORD-2,CUS-2,Completed,3\n");

        Assert.Null(file.FileError);
        Assert.Empty(file.Errors);
        Assert.Equal(new OrderEvent("ORD-1", "CUS-1", "Pending", 10.50m, Modified), file.Rows[0].Order);
        Assert.Equal(3, file.Rows[1].Line); // 1-based, header is line 1
        Assert.Equal(3m, file.Rows[1].Order.Amount);
    }

    [Fact]
    public void OccurredAtColumnColumnOrderCaseWindowsLineEndingsBomAndQuotesAreAccepted()
    {
        var file = Parse("\uFEFFAMOUNT,Status,occurredAt,CustomerId,OrderId\r\n\"5.5\",Failed,2026-01-02T03:04:05Z,\"CUS-1\",\"ORD-1\"\r\n");

        Assert.Null(file.FileError);
        var order = Assert.Single(file.Rows).Order;
        Assert.Equal(new OrderEvent("ORD-1", "CUS-1", "Failed", 5.5m, new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero)), order);
    }

    [Fact]
    public void BadRowsAreReportedWithTheirLineAndGoodRowsStillGo()
    {
        var file = Parse(
            "orderId,customerId,status,amount\n" +
            "ORD-1,CUS-1,Pending,10\n" +      // line 2 ok
            "ORD-2,CUS-1,Shipped,10\n" +      // line 3 bad status
            "ORD-3,CUS-1,Pending,-4\n" +      // line 4 bad amount
            "ORD 4,CUS-1,Pending,4\n" +       // line 5 bad id
            "ORD-5,CUS-1,Pending\n" +         // line 6 field count
            "ORD-6,CUS-1,Pending,1e3\n" +     // line 7 exponent not accepted
            "ORD-1,CUS-1,Pending,11\n");      // line 8 duplicate of line 2

        Assert.Equal([2], file.Rows.Select(r => r.Line));
        Assert.Equal([3, 4, 5, 6, 7, 8], file.Errors.Select(e => e.Line));
        Assert.Contains("first seen on line 2", file.Errors[^1].Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData("orderId,customerId,status\nORD-1,CUS-1,Pending\n")]       // missing amount column
    [InlineData("orderId,customerId,status,amount\n")]                      // header only
    [InlineData("orderId,\"customerId,status,amount\nORD-1,CUS-1,Pending,1\n")] // open quote in the header
    public void UnusableFilesAreRejectedAsAWhole(string csv)
    {
        var file = Parse(csv);

        Assert.NotNull(file.FileError);
        Assert.Empty(file.Rows);
    }

    [Fact]
    public void BinaryContentIsRejected() =>
        Assert.NotNull(OrderFileParser.Parse([0xFF, 0xFE, 0x00, 0x80, 0xC3, 0x28], Modified, 10).FileError);

    [Fact]
    public void TooManyRowsRejectTheWholeFile()
    {
        var csv = "orderId,customerId,status,amount\n" + string.Join('\n', Enumerable.Range(1, 11).Select(i => $"ORD-{i},CUS-1,Pending,1"));

        Assert.Contains("more than 10", Parse(csv, maxRows: 10).FileError, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void AnyLineEndingIsAccepted(string eol)
    {
        var file = Parse("orderId,customerId,status,amount" + eol + "ORD-1,CUS-1,Pending,1" + eol + "ORD-2,CUS-1,Pending,2" + eol);

        Assert.Null(file.FileError);
        Assert.Equal([2, 3], file.Rows.Select(r => r.Line));
    }

    [Theory]
    [InlineData("03/04/2026")]
    [InlineData("2026-01-02")]
    [InlineData("2026-01-02T03:04:05")]
    [InlineData("12:30")]
    [InlineData("yesterday")]
    public void OccurredAtMustBeIsoWithAnOffset(string value)
    {
        var file = Parse("orderId,customerId,status,amount,occurredAt\nORD-1,CUS-1,Pending,1," + value + "\n");

        Assert.Empty(file.Rows);
        Assert.Contains("ISO 8601", Assert.Single(file.Errors).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OccurredAtWithAnOffsetKeepsTheInstant()
    {
        var file = Parse("orderId,customerId,status,amount,occurredAt\nORD-1,CUS-1,Pending,1,2026-01-02T03:04:05+02:00\n");

        Assert.Equal(new DateTimeOffset(2026, 1, 2, 1, 4, 5, TimeSpan.Zero), file.Rows.Single().Order.OccurredAt);
    }

    [Fact]
    public void ALineBreakInsideQuotesIsNotSupportedAndRejectsBothHalvesWithTheirPhysicalLineNumbers()
    {
        var file = Parse("orderId,customerId,status,amount\nORD-1,CUS-1,Pending,\"10.00\nnote\"\nORD-2,CUS-2,Pending,5\n");

        Assert.Equal(["ORD-2"], file.Rows.Select(r => r.Order.OrderId));
        Assert.Equal([2, 3], file.Errors.Select(e => e.Line)); // the torn row, on the lines it occupies
    }

    [Fact]
    public void QuotedCommasAndEscapedQuotesStayInsideTheField() =>
        Assert.Equal(["a,b", "say \"hi\"", "c"], OrderFileParser.SplitCsv("\"a,b\",\"say \"\"hi\"\"\",c"));
}

public class SpoolProcessorTests
{
    private sealed class FakeStore : ISpoolStore
    {
        public Dictionary<string, byte[]> Results { get; } = [];

        public List<(string Name, string Folder, string Sha)> Archived { get; } = [];

        public Task WriteResultAsync(string resultName, byte[] json, CancellationToken ct)
        {
            Results[resultName] = json;
            return Task.CompletedTask;
        }

        public Task ArchiveAsync(string name, string folder, string sha, CancellationToken ct)
        {
            Archived.Add((name, folder, sha));
            return Task.CompletedTask;
        }
    }

    private static readonly DateTimeOffset Modified = new(2026, 12, 17, 8, 0, 0, TimeSpan.Zero);
    private const string Good = "orderId,customerId,status,amount\nORD-1,CUS-1,Pending,10\nORD-2,CUS-2,Completed,20\nORD-3,CUS-3,Failed,30\n";

    private readonly FakeStore _store = new();
    private readonly RecordingEventPublisher _publisher = new();

    private SpoolProcessor Create(SpoolOptions? options = null) =>
        new(options ?? new SpoolOptions(), _store, _publisher, TimeProvider.System, NullLogger<SpoolProcessor>.Instance);

    private static MemoryStream Stream(string csv) => new(Encoding.UTF8.GetBytes(csv));

    [Fact]
    public async Task EveryValidRowIsSentToTheIntegrationQueueWithAStableMessageId()
    {
        var result = await Create().ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None);

        Assert.Equal(FileOutcome.Processed, result.Outcome);
        Assert.Equal(3, result.Sent);
        Assert.All(_publisher.Events, e => Assert.Equal(Queues.Integration, e.Destination));
        Assert.Equal([EventTypes.OrderCreated, EventTypes.OrderCompleted, EventTypes.OrderFailed], _publisher.Events.OrderBy(e => e.MessageId).Select(e => e.EventType));
        Assert.Equal([$"{result.Sha256}-2", $"{result.Sha256}-3", $"{result.Sha256}-4"], _publisher.Events.Select(e => e.MessageId).Order());
        Assert.All(_publisher.Events, e => Assert.Equal($"file-{result.Sha256}", e.CorrelationId));
    }

    [Fact]
    public async Task TheResultIsWrittenAndTheOriginalIsArchivedNextToIt()
    {
        var result = await Create().ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None);

        var json = JsonDocument.Parse(_store.Results[$"orders.csv.{result.Sha256}.result.json"]).RootElement;
        Assert.Equal("Processed", json.GetProperty("outcome").GetString());
        Assert.Equal(3, json.GetProperty("sent").GetInt32());
        Assert.Equal(("orders.csv", "processed", result.Sha256), Assert.Single(_store.Archived));
    }

    [Fact]
    public async Task ReprocessingTheSameFileSendsTheSameIdsSoDuplicatesAreDroppedDownstream()
    {
        var processor = Create();

        var first = await processor.ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None);
        var second = await processor.ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None);

        Assert.Equal(first.Sha256, second.Sha256);
        Assert.Equal(3, _publisher.Events.Select(e => e.MessageId).Distinct().Count());
        Assert.Equal(6, _publisher.Events.Count);
    }

    [Fact]
    public async Task IdenticalContentUnderAnotherNameIsAnotherDelivery()
    {
        var processor = Create();

        var a = await processor.ProcessAsync("a.csv", Stream(Good), Modified, CancellationToken.None);
        var b = await processor.ProcessAsync("b.csv", Stream(Good), Modified, CancellationToken.None);

        Assert.NotEqual(a.Sha256, b.Sha256);
        Assert.Equal(6, _publisher.Events.Select(e => e.MessageId).Distinct().Count()); // none of b's rows is dropped as a duplicate of a's
    }

    [Fact]
    public async Task AFileWhoseRowsAreAllInvalidIsRejectedNotPartiallyProcessed()
    {
        var result = await Create().ProcessAsync("orders.csv", Stream("orderId,customerId,status,amount\nORD-1,CUS-1,Shipped,5\nORD-2,CUS-1,Shipped,6\n"), Modified, CancellationToken.None);

        Assert.Equal(FileOutcome.Rejected, result.Outcome);
        Assert.Equal((0, 2), (result.Sent, result.Refused));
        Assert.Empty(_publisher.Events);
        Assert.Equal("rejected", Assert.Single(_store.Archived).Folder);
    }

    [Fact]
    public async Task AnEditedFileWithTheSameNameGetsNewIds()
    {
        var processor = Create();

        var first = await processor.ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None);
        var second = await processor.ProcessAsync("orders.csv", Stream(Good.Replace("10", "11", StringComparison.Ordinal)), Modified, CancellationToken.None);

        Assert.NotEqual(first.Sha256, second.Sha256);
        Assert.Equal(6, _publisher.Events.Select(e => e.MessageId).Distinct().Count());
    }

    [Fact]
    public async Task BadRowsArePartiallyProcessedAndListedInTheResult()
    {
        var result = await Create().ProcessAsync("orders.csv", Stream(Good + "ORD-9,CUS-9,Nope,5\n"), Modified, CancellationToken.None);

        Assert.Equal(FileOutcome.PartiallyProcessed, result.Outcome);
        Assert.Equal((3, 1), (result.Sent, result.Refused));
        Assert.Equal(5, Assert.Single(result.Errors).Line);
        Assert.Equal("processed", Assert.Single(_store.Archived).Folder);
    }

    [Theory]
    [InlineData("orders.txt", Good)]
    [InlineData("orders.csv", "nonsense")]
    [InlineData("orders.csv", "")]
    public async Task UnusableFilesAreRejectedSentNowhereAndKeptInTheRejectedFolder(string name, string content)
    {
        var result = await Create().ProcessAsync(name, Stream(content), Modified, CancellationToken.None);

        Assert.Equal(FileOutcome.Rejected, result.Outcome);
        Assert.NotNull(result.FileError);
        Assert.Empty(_publisher.Events);
        Assert.Equal("rejected", Assert.Single(_store.Archived).Folder);
        Assert.Single(_store.Results);
    }

    [Fact]
    public async Task AnOversizedFileIsRejectedWithoutBeingReadWholeAndTheOriginalIsKept()
    {
        var options = new SpoolOptions { MaxFileBytes = 1024 };

        var first = await Create(options).ProcessAsync("big.csv", Stream(new string('a', 5000)), Modified, CancellationToken.None);
        var second = await Create(options).ProcessAsync("big.csv", Stream(new string('b', 5000)), Modified, CancellationToken.None);

        Assert.Equal(FileOutcome.Rejected, first.Outcome);
        Assert.NotEqual(first.Sha256, second.Sha256); // a second oversize file with the same name must not overwrite the first one's evidence
        Assert.All(_store.Archived, a => Assert.Equal("rejected", a.Folder));
        Assert.Equal(2, _store.Results.Count);
    }

    [Fact]
    public async Task IfPublishingFailsNothingIsWrittenOrMovedSoTheFileIsRetried()
    {
        _publisher.FailStored = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create().ProcessAsync("orders.csv", Stream(Good), Modified, CancellationToken.None));

        Assert.Empty(_store.Results);
        Assert.Empty(_store.Archived);
    }

    [Fact]
    public void WeakOptionsAreRefused() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpoolOptions { PublishConcurrency = 0 }.Validate());
}

/// <summary>File -> spool processor -> (queue) -> Integration Service handler -> ERP mock.</summary>
public sealed class SpoolEndToEndTests : IDisposable
{
    private readonly WebApplicationFactory<ErpMockSvc::Program> _erp = new();

    public void Dispose() => _erp.Dispose();

    private sealed class NullStore : ISpoolStore
    {
        public Task WriteResultAsync(string resultName, byte[] json, CancellationToken ct) => Task.CompletedTask;

        public Task ArchiveAsync(string name, string folder, string sha, CancellationToken ct) => Task.CompletedTask;
    }

    private static async Task DeliverAsync(RecordingEventPublisher queue, IdempotentIntegrationHandler handler)
    {
        foreach (var e in queue.Events)
        {
            await handler.HandleAsync(
                new IntegrationMessage(e.MessageId, e.EventType, e.CorrelationId, 1, BinaryData.FromObjectAsJson(e.Payload)), CancellationToken.None);
        }
    }

    [Fact]
    public async Task ALegacyFileEndsUpInTheErpAndARedeliveryDoesNotTouchItAgain()
    {
        var queue = new RecordingEventPublisher();
        var processor = new SpoolProcessor(new SpoolOptions(), new NullStore(), queue, TimeProvider.System, NullLogger<SpoolProcessor>.Instance);
        var csv = "orderId,customerId,status,amount\nLEG-1,CUS-1,Pending,12.5\nLEG-2,CUS-2,Completed,40\n";
        await processor.ProcessAsync("legacy.csv", new MemoryStream(Encoding.UTF8.GetBytes(csv)), DateTimeOffset.UtcNow, CancellationToken.None);

        var erp = new ErpClient(new SingleClientFactory(_erp.CreateClient()), new ErpResilienceOptions());
        var handler = new IdempotentIntegrationHandler(
            new ErpIntegrationHandler(erp, new ProcessingGate(TimeProvider.System), NullLogger<ErpIntegrationHandler>.Instance), new InMemoryProcessedMessageStore(), NullLogger<IdempotentIntegrationHandler>.Instance);

        await DeliverAsync(queue, handler);
        await DeliverAsync(queue, handler); // the broker delivers at least once

        using var client = _erp.CreateClient();
        var one = await client.GetFromJsonAsync<JsonElement>("/erp/orders/LEG-1");
        var two = await client.GetFromJsonAsync<JsonElement>("/erp/orders/LEG-2");
        Assert.Equal("Pending", one.GetProperty("status").GetString());
        Assert.Equal("Completed", two.GetProperty("status").GetString());
        Assert.Equal(1, one.GetProperty("revision").GetInt32()); // second delivery was recognised, ERP untouched
    }
}

/// <summary>
/// Runs the Blob Storage side against a real emulator. Opt-in: start Azurite
/// (<c>docker run -p 10000:10000 mcr.microsoft.com/azure-storage/azurite azurite-blob --blobHost 0.0.0.0</c>) and set
/// <c>AZURITE_CONNECTION=UseDevelopmentStorage=true</c>; without it the test passes without doing anything.
/// </summary>
public class BlobSpoolStoreAzuriteTests
{
    [Fact]
    public async Task AFileFlowsFromIncomingToArchiveWithItsResultAndIsRemovedFromIncoming()
    {
        var connection = Environment.GetEnvironmentVariable("AZURITE_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
        {
            return;
        }

        var service = new Azure.Storage.Blobs.BlobServiceClient(connection);
        var incoming = service.GetBlobContainerClient("incoming");
        await incoming.CreateIfNotExistsAsync();
        var name = $"spool-{Guid.NewGuid():N}.csv";
        var csv = "orderId,customerId,status,amount\nSP-1,CUS-1,Pending,9\n";
        await incoming.GetBlobClient(name).UploadAsync(BinaryData.FromString(csv));

        var queue = new RecordingEventPublisher();
        var processor = new SpoolProcessor(new SpoolOptions(), new BlobSpoolStore(service), queue, TimeProvider.System, NullLogger<SpoolProcessor>.Instance);
        var blob = incoming.GetBlobClient(name);
        var modified = (await blob.GetPropertiesAsync()).Value.LastModified;
        await using var content = await blob.OpenReadAsync();

        var result = await processor.ProcessAsync(name, content, modified, CancellationToken.None);

        var outgoing = service.GetBlobContainerClient("outgoing");
        Assert.False((await incoming.GetBlobClient(name).ExistsAsync()).Value);
        var archived = outgoing.GetBlobClient($"processed/{result.Sha256}/{name}");
        Assert.Equal(csv, (await archived.DownloadContentAsync()).Value.Content.ToString());
        Assert.True((await outgoing.GetBlobClient($"{name}.{result.Sha256}.result.json").ExistsAsync()).Value);
        Assert.Single(queue.Events);
    }
}

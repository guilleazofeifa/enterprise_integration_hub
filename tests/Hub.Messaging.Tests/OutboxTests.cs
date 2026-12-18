using System.Text.Json;
using System.Text.Json.Nodes;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using Hub.Messaging.Outbox;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hub.Messaging.Tests;

public class OutboxEventTests
{
    private static readonly OrderEvent Payload = new("ORD-1", "CUS-1", "Pending", 10m, DateTimeOffset.UnixEpoch);

    [Fact]
    public void CreateKeepsDestinationTypeCorrelationAndPayload()
    {
        var e = OutboxEvent.Create(Topics.Orders, EventTypes.OrderCreated, "trace-1", Payload, DateTimeOffset.UnixEpoch);

        Assert.Equal(Topics.Orders, e.Destination);
        Assert.Equal(EventTypes.OrderCreated, e.EventType);
        Assert.Equal("trace-1", e.CorrelationId);
        Assert.Equal("ORD-1", e.Payload.GetProperty("orderId").GetString());
        Assert.NotEqual(OutboxEvent.Create(Topics.Orders, "x", "t", Payload, DateTimeOffset.UnixEpoch).Id, e.Id);
    }

    [Fact]
    public void MissingCorrelationIdIsGenerated() =>
        Assert.Equal(32, OutboxEvent.Create(Topics.Orders, "x", null, Payload, DateTimeOffset.UnixEpoch).CorrelationId.Length);

    [Fact]
    public void AppendToAddsEventsAfterTheOnesAlreadyPending()
    {
        var first = OutboxEvent.Create(Topics.Orders, "A", "c", Payload, DateTimeOffset.UnixEpoch);
        var second = OutboxEvent.Create(Topics.Orders, "B", "c", Payload, DateTimeOffset.UnixEpoch);
        var document = new JsonObject { ["id"] = "ORD-1" };

        OutboxEvent.AppendTo(document, [first]);
        OutboxEvent.AppendTo(document, [second]);

        var pending = (JsonArray)document[OutboxEvent.PropertyName]!;
        Assert.Equal(["A", "B"], pending.Select(n => n!["eventType"]!.GetValue<string>()));
    }

    [Fact]
    public void ServiceBusMessageUsesTheEventIdSoRepublishingIsADuplicate()
    {
        var e = OutboxEvent.Create(Topics.Orders, EventTypes.OrderCreated, "trace-9", Payload, DateTimeOffset.UnixEpoch);

        var a = ServiceBusEventPublisher.BuildMessage(e.EventType, e.Payload, e.CorrelationId, e.Id);
        var b = ServiceBusEventPublisher.BuildMessage(e.EventType, e.Payload, e.CorrelationId, e.Id);

        Assert.Equal(e.Id, a.MessageId);
        Assert.Equal(a.MessageId, b.MessageId); // the broker's duplicate detection drops the second
        Assert.Equal("trace-9", a.CorrelationId);
        using var json = JsonDocument.Parse(a.Body);
        Assert.Equal("ORD-1", json.RootElement.GetProperty("orderId").GetString());
    }
}

public class OutboxRelayTests
{
    private sealed class FakeSource(params PendingOutbox[] pending) : IOutboxSource
    {
        public List<(string Document, string[] Ids)> Completed { get; } = [];

        public bool Contended { get; set; }

        public bool ThrowOnComplete { get; set; }

        public Task<IReadOnlyList<PendingOutbox>> GetPendingAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PendingOutbox>>(pending);

        public Task<bool> CompleteAsync(PendingOutbox p, IReadOnlyCollection<string> publishedIds, CancellationToken ct)
        {
            if (ThrowOnComplete)
            {
                throw new InvalidOperationException("cosmos 429");
            }

            Completed.Add((p.DocumentId, [.. publishedIds]));
            return Task.FromResult(!Contended);
        }
    }

    private sealed class FakePublisher : IEventPublisher
    {
        public List<string> Sent { get; } = [];

        public string? FailOn { get; set; }

        public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) => Task.CompletedTask;

        public Task PublishStoredAsync(OutboxEvent e, CancellationToken ct)
        {
            if (e.Id == FailOn)
            {
                throw new InvalidOperationException("broker down");
            }

            Sent.Add(e.Id);
            return Task.CompletedTask;
        }
    }

    private static OutboxEvent Event(string id) =>
        new(id, Topics.Orders, "OrderCreated", "c", DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(new { }));

    private static OutboxRelay Relay(IOutboxSource source, IEventPublisher publisher) =>
        new(source, publisher, new OutboxRelayOptions(), NullLogger<OutboxRelay>.Instance);

    [Fact]
    public async Task PublishesInOrderAndClearsWhatWentOut()
    {
        var source = new FakeSource(new PendingOutbox("ORD-1", "CUS-1", "e1", [Event("a"), Event("b")]), new PendingOutbox("ORD-2", "CUS-2", "e2", [Event("c")]));
        var publisher = new FakePublisher();

        var count = await Relay(source, publisher).RelayOnceAsync(CancellationToken.None);

        Assert.Equal(3, count);
        Assert.Equal(["a", "b", "c"], publisher.Sent);
        Assert.Equal(2, source.Completed.Count);
        Assert.Equal("a,b", string.Join(",", source.Completed[0].Ids));
        Assert.Equal("c", string.Join(",", source.Completed[1].Ids));
    }

    [Fact]
    public async Task NothingPendingPublishesNothing() =>
        Assert.Equal(0, await Relay(new FakeSource(), new FakePublisher()).RelayOnceAsync(CancellationToken.None));

    [Fact]
    public async Task ABrokerFailureKeepsTheUnsentTailAndClearsOnlyThePrefix()
    {
        var source = new FakeSource(new PendingOutbox("ORD-1", "CUS-1", "e1", [Event("a"), Event("b"), Event("c")]));
        var publisher = new FakePublisher { FailOn = "b" };

        var count = await Relay(source, publisher).RelayOnceAsync(CancellationToken.None);

        Assert.Equal(1, count);
        Assert.Equal(["a"], publisher.Sent); // order preserved: c is not sent past the failing b
        var cleared = Assert.Single(source.Completed);
        Assert.Equal("a", string.Join(",", cleared.Ids));
    }

    [Fact]
    public async Task OneUnpublishableDocumentDoesNotBlockTheOthers()
    {
        var source = new FakeSource(
            new PendingOutbox("ORD-BAD", "CUS-1", "e1", [Event("bad")]),
            new PendingOutbox("ORD-2", "CUS-2", "e2", [Event("c")]),
            new PendingOutbox("ORD-3", "CUS-3", "e3", [Event("d")]));
        var publisher = new FakePublisher { FailOn = "bad" };

        var count = await Relay(source, publisher).RelayOnceAsync(CancellationToken.None);

        Assert.Equal(2, count);
        Assert.Equal(["c", "d"], publisher.Sent);
        Assert.DoesNotContain(source.Completed, c => c.Document == "ORD-BAD");
    }

    [Fact]
    public async Task AFailureClearingDoesNotHideOrAbortTheRest()
    {
        var source = new FakeSource(
            new PendingOutbox("ORD-1", "CUS-1", "e1", [Event("a")]),
            new PendingOutbox("ORD-2", "CUS-2", "e2", [Event("b")])) { ThrowOnComplete = true };
        var publisher = new FakePublisher();

        var count = await Relay(source, publisher).RelayOnceAsync(CancellationToken.None);

        Assert.Equal(0, count); // published but not cleared: not "done", so the running relay backs off instead of looping
        Assert.Equal(["a", "b"], publisher.Sent);
    }

    [Fact]
    public async Task NoBrokerNeverReportsOutboxEventsAsDelivered()
    {
        var publisher = new NoOpEventPublisher(NullLogger<NoOpEventPublisher>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishStoredAsync(Event("a"), CancellationToken.None));
    }

    [Fact]
    public async Task ADocumentChangedMeanwhileIsLeftForTheNextPassAndRepublishedAsDuplicates()
    {
        var pending = new PendingOutbox("ORD-1", "CUS-1", "e1", [Event("a")]);
        var source = new FakeSource(pending) { Contended = true };
        var publisher = new FakePublisher();
        var relay = Relay(source, publisher);

        await relay.RelayOnceAsync(CancellationToken.None);
        await relay.RelayOnceAsync(CancellationToken.None);

        // Same id twice: the broker drops the duplicate and the consumer recognises it.
        Assert.Equal(["a", "a"], publisher.Sent);
    }
}

public class OutboxDocumentsTests
{
    private sealed record Thing(string Id, string Name)
    {
        public string? ETag { get; init; }
    }

    private static Thing WithETag(Thing t, string etag) => t with { ETag = etag };

    [Theory]
    [InlineData("v3", "v3")]
    [InlineData("\"v3\"", "v3")]
    [InlineData("  \"v3\" ", "v3")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ETagsAreComparedWithoutQuotesOrWhitespace(string? input, string? expected) =>
        Assert.Equal(expected, OutboxDocuments.NormalizeETag(input));

    [Fact]
    public void NewDocumentStartsAtVersionOneWithItsEventsAndWithoutCosmosEtag()
    {
        var e = OutboxEvent.Create("orders-topic", "OrderCreated", "c", new { }, DateTimeOffset.UnixEpoch);

        var document = OutboxDocuments.NewDocument(WithETag(new Thing("t-1", "A"), "ignored"), [e]);

        Assert.Equal(1, document[OutboxDocuments.VersionProperty]!.GetValue<long>());
        Assert.False(document.ContainsKey("_etag"));
        Assert.Single((System.Text.Json.Nodes.JsonArray)document[OutboxEvent.PropertyName]!);
    }

    [Fact]
    public void TheClientETagComesFromTheVersionNotFromCosmos()
    {
        var document = OutboxDocuments.NewDocument(new Thing("t-1", "A"), []);
        document[OutboxDocuments.VersionProperty] = 7;
        document["_etag"] = "\"cosmos-system-etag\"";

        var thing = OutboxDocuments.FromDocument<Thing>(document, WithETag);

        Assert.Equal("v7", thing.ETag);
    }
}

public class OutboxRelayBackoffTests
{
    private sealed class Source(bool contended = false, bool throwOnComplete = false) : IOutboxSource
    {
        public Task<IReadOnlyList<PendingOutbox>> GetPendingAsync(int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PendingOutbox>>([new PendingOutbox("ORD-1", "CUS-1", "e1", [new OutboxEvent("a", Topics.Orders, "OrderCreated", "c", DateTimeOffset.UnixEpoch, JsonSerializer.SerializeToElement(new { }))])]);

        public Task<bool> CompleteAsync(PendingOutbox p, IReadOnlyCollection<string> publishedIds, CancellationToken ct) =>
            throwOnComplete ? throw new InvalidOperationException("cosmos 429") : Task.FromResult(!contended);
    }

    private sealed class Publisher : IEventPublisher
    {
        public bool Fail { get; set; }

        public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) => Task.CompletedTask;

        public Task PublishStoredAsync(OutboxEvent e, CancellationToken ct) => Fail ? throw new InvalidOperationException("broker down") : Task.CompletedTask;
    }

    private static OutboxRelay Relay(IOutboxSource source, IEventPublisher publisher) =>
        new(source, publisher, new OutboxRelayOptions(), NullLogger<OutboxRelay>.Instance);

    [Fact]
    public async Task EventsThatWerePublishedButNotClearedDoNotCountAsDoneSoTheRelayBacksOff()
    {
        var contended = await Relay(new Source(contended: true), new Publisher()).RelayPassAsync(CancellationToken.None);
        var broken = await Relay(new Source(throwOnComplete: true), new Publisher()).RelayPassAsync(CancellationToken.None);

        Assert.Equal(new RelayPass(0, true), contended);
        Assert.Equal(new RelayPass(0, true), broken);
    }

    [Fact]
    public async Task APublishFailureAlsoMakesTheRelayBackOff() =>
        Assert.Equal(new RelayPass(0, true), await Relay(new Source(), new Publisher { Fail = true }).RelayPassAsync(CancellationToken.None));

    [Fact]
    public async Task AFullyCleanPassKeepsDraining() =>
        Assert.Equal(new RelayPass(1, false), await Relay(new Source(), new Publisher()).RelayPassAsync(CancellationToken.None));

    [Fact]
    public async Task TheRunningRelayDoesNotRepublishInATightLoopWhenClearingKeepsFailing()
    {
        var publisher = new CountingPublisher();
        var relay = new OutboxRelay(new Source(throwOnComplete: true), publisher, new OutboxRelayOptions { PollInterval = TimeSpan.FromMilliseconds(200) }, NullLogger<OutboxRelay>.Instance);

        await relay.StartAsync(CancellationToken.None);
        await Task.Delay(700);
        await relay.StopAsync(CancellationToken.None);

        Assert.InRange(publisher.Sent, 1, 6); // one pass per poll interval (about 4), not thousands
    }

    private sealed class CountingPublisher : IEventPublisher
    {
        private int _sent;

        public int Sent => Volatile.Read(ref _sent);

        public Task PublishAsync<T>(string destination, string eventType, T payload, CancellationToken ct) => Task.CompletedTask;

        public Task PublishStoredAsync(OutboxEvent e, CancellationToken ct)
        {
            Interlocked.Increment(ref _sent);
            return Task.CompletedTask;
        }
    }
}

extern alias IntegrationSvc;

using System.Text.Json;
using System.Text.RegularExpressions;
using Hub.Messaging;
using Hub.Messaging.Contracts;
using IntegrationSvc::IntegrationService.Erp;
using IntegrationSvc::IntegrationService.Messaging;
using IntegrationSvc::IntegrationService.Notifications;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Hub.Services.IntegrationTests;

public class FailureTrackerTests
{
    private static readonly NotificationOptions Options = new() { EscalationThreshold = 3, EscalationWindow = TimeSpan.FromMinutes(5), EscalationCooldown = TimeSpan.FromMinutes(30) };
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

    private FailureTracker Create() => new(Options, _time);

    [Fact]
    public void BelowTheThresholdNothingEscalates()
    {
        var tracker = Create();

        Assert.Null(tracker.Record("m-1", "OrderCreated", "erp down"));
        Assert.Null(tracker.Record("m-2", "OrderCreated", "erp down"));
    }

    [Fact]
    public void OneMessageRetriedManyTimesIsOneFailureNotMany()
    {
        var tracker = Create();

        for (var i = 0; i < 10; i++)
        {
            Assert.Null(tracker.Record("poison", "OrderCreated", "bad"));
        }

        Assert.Null(tracker.Record("other", "OrderCreated", "bad")); // two distinct messages: still below 3
        Assert.NotNull(tracker.Record("third", "OrderCreated", "bad"));
    }

    [Fact]
    public void CrossingTheThresholdEscalatesOnceWithASummary()
    {
        var tracker = Create();
        tracker.Record("m-1", "OrderCreated", "a");
        tracker.Record("m-1", "OrderCreated", "a"); // a retry of the same message
        _time.Now += TimeSpan.FromMinutes(1);
        tracker.Record("m-2", "OrderCompleted", "b");
        _time.Now += TimeSpan.FromMinutes(1);

        var escalation = tracker.Record("m-3", "OrderCreated", "latest reason");

        Assert.NotNull(escalation);
        Assert.Equal((3, 4), (escalation.FailureCount, escalation.AttemptCount));
        Assert.Equal(300, escalation.WindowSeconds);
        Assert.Equal(["OrderCompleted", "OrderCreated"], escalation.EventTypes);
        Assert.Equal("latest reason", escalation.LastReason);
        Assert.Equal(_time.Now - TimeSpan.FromMinutes(2), escalation.FirstFailureAt);
    }

    [Fact]
    public void ASubMinuteWindowIsReportedInSecondsNotAsZeroMinutes()
    {
        var tracker = new FailureTracker(new NotificationOptions { EscalationThreshold = 2, EscalationWindow = TimeSpan.FromSeconds(90), EscalationCooldown = TimeSpan.FromMinutes(5) }, _time);
        tracker.Record("m-1", "OrderCreated", "x");

        Assert.Equal(90, tracker.Record("m-2", "OrderCreated", "x")!.WindowSeconds);
    }

    [Fact]
    public void WhileTheTeamHasAlreadyBeenToldFurtherFailuresStayQuiet()
    {
        var tracker = Create();
        for (var i = 0; i < 3; i++)
        {
            tracker.Record($"m-{i}", "OrderCreated", "x");
        }

        _time.Now += TimeSpan.FromMinutes(10);

        Assert.Null(tracker.Record("m-new", "OrderCreated", "x")); // still inside the 30 minute cooldown
    }

    [Fact]
    public void AfterTheCooldownContinuingFailuresEscalateAgain()
    {
        var tracker = Create();
        for (var i = 0; i < 3; i++)
        {
            tracker.Record($"m-{i}", "OrderCreated", "x");
        }

        _time.Now += TimeSpan.FromMinutes(31);
        tracker.Record("n-1", "OrderCreated", "x");
        tracker.Record("n-2", "OrderCreated", "x");

        Assert.NotNull(tracker.Record("n-3", "OrderCreated", "x"));
    }

    [Fact]
    public void FailuresOlderThanTheWindowDoNotCount()
    {
        var tracker = Create();
        tracker.Record("m-1", "OrderCreated", "x");
        tracker.Record("m-2", "OrderCreated", "x");
        _time.Now += TimeSpan.FromMinutes(6);

        Assert.Null(tracker.Record("m-3", "OrderCreated", "x")); // only one failure is inside the window
    }

    [Fact]
    public void WeakOptionsAreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NotificationOptions { EscalationThreshold = 1 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NotificationOptions { EscalationCooldown = TimeSpan.FromMinutes(1) }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new NotificationOptions { PublishTimeout = TimeSpan.Zero }.Validate());
        new NotificationOptions().Validate();
    }

    [Fact]
    public void NotificationsAreOffUntilTheTopicExists() =>
        Assert.False(new NotificationOptions().Enabled);
}

public class FailureNotifierTests
{
    private readonly RecordingEventPublisher _publisher = new();
    private readonly FixedTime _time = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
    private readonly NotificationOptions _options = new() { MaxDeliveryCount = 5, EscalationThreshold = 3 };

    private FailureNotifier Create() =>
        new(_publisher, new FailureTracker(_options, _time), _options, _time, NullLogger<FailureNotifier>.Instance);

    private static IntegrationMessage Message(int delivery = 1, string body = """{"orderId":"ORD-1","customerId":"CUS-1","amount":10}""", string id = "m-1") =>
        new(id, "OrderCreated", "corr-1", delivery, BinaryData.FromString(body));

    [Fact]
    public async Task APermanentFailureAnnouncesTheDeadLetteredMessage()
    {
        await Create().OnPermanentFailureAsync(Message(), new PermanentIntegrationException("ERP rejected the order"), CancellationToken.None);

        var published = Assert.Single(_publisher.Events);
        Assert.Equal(Topics.IntegrationFailures, published.Destination);
        Assert.Equal(EventTypes.IntegrationFailed, published.EventType);
        var failure = RecordingEventPublisher.As<IntegrationFailureEvent>(published.Payload);
        Assert.Equal((IntegrationFailureKinds.DeadLettered, "OrderCreated", "m-1", "ORD-1", "corr-1"), (failure.Kind, failure.EventType, failure.MessageId, failure.OrderId, failure.CorrelationId));
        Assert.Equal("ERP rejected the order", failure.Reason);
    }

    [Fact]
    public async Task TheBrokerEnvelopeCarriesTheFailedMessagesCorrelationIdSoItCanBeTracedThere()
    {
        await Create().OnPermanentFailureAsync(Message(), new PermanentIntegrationException("bad"), CancellationToken.None);

        Assert.Equal("corr-1", Assert.Single(_publisher.Events).CorrelationId);
    }

    [Fact]
    public async Task ATransientFailureWithAttemptsLeftIsNotAnnounced()
    {
        await Create().OnTransientFailureAsync(Message(delivery: 4), new TransientIntegrationException("erp 503"), CancellationToken.None);

        Assert.Empty(_publisher.Events);
    }

    [Fact]
    public async Task TheLastTransientAttemptIsAnnouncedBecauseTheBrokerDeadLettersIt()
    {
        await Create().OnTransientFailureAsync(Message(delivery: 5), new TransientIntegrationException("erp 503"), CancellationToken.None);

        var failure = RecordingEventPublisher.As<IntegrationFailureEvent>(Assert.Single(_publisher.Events).Payload);
        Assert.Equal(IntegrationFailureKinds.RetriesExhausted, failure.Kind);
        Assert.Equal(5, failure.DeliveryCount);
    }

    [Fact]
    public async Task AnUnexpectedExceptionIsAnnouncedLikeAnyOtherLastAttempt()
    {
        // e.g. the idempotency store (Cosmos) is down: not a Transient/PermanentIntegrationException, still ends in the DLQ.
        await Create().OnTransientFailureAsync(Message(delivery: 5), new InvalidOperationException("cosmos 429"), CancellationToken.None);

        Assert.Equal("cosmos 429", RecordingEventPublisher.As<IntegrationFailureEvent>(Assert.Single(_publisher.Events).Payload).Reason);
    }

    [Fact]
    public async Task FailuresOfDifferentMessagesEscalateOnceAfterTheFailureNotifications()
    {
        var notifier = Create();

        for (var i = 0; i < 4; i++)
        {
            await notifier.OnPermanentFailureAsync(Message(id: $"m-{i}"), new PermanentIntegrationException("bad"), CancellationToken.None);
        }

        Assert.Equal(4, _publisher.Events.Count(e => e.EventType == EventTypes.IntegrationFailed));
        var escalation = Assert.Single(_publisher.Events, e => e.EventType == EventTypes.IntegrationEscalated);
        Assert.Equal(3, RecordingEventPublisher.As<IntegrationEscalationEvent>(escalation.Payload).FailureCount);
    }

    [Fact]
    public async Task RetriesOfOneMessageNeverEscalate()
    {
        var notifier = Create();

        for (var i = 0; i < 8; i++)
        {
            await notifier.OnTransientFailureAsync(Message(delivery: 1), new TransientIntegrationException("erp down"), CancellationToken.None);
        }

        Assert.Empty(_publisher.Events);
    }

    [Fact]
    public async Task TransientRetriesOfSeveralMessagesCanEscalateAnOutageBeforeAnythingIsDeadLettered()
    {
        var notifier = Create();

        for (var i = 0; i < 3; i++)
        {
            await notifier.OnTransientFailureAsync(Message(delivery: 1, id: $"m-{i}"), new TransientIntegrationException("erp down"), CancellationToken.None);
        }

        Assert.Equal(EventTypes.IntegrationEscalated, Assert.Single(_publisher.Events).EventType);
    }

    [Fact]
    public async Task ABrokenNotificationChannelNeverBreaksMessageHandling()
    {
        _publisher.FailStored = true;

        await Create().OnPermanentFailureAsync(Message(), new PermanentIntegrationException("bad"), CancellationToken.None); // must not throw
    }

    [Fact]
    public async Task ReasonsAreSingleLineShortAndNeverCarryThePayload()
    {
        var longReason = "line one\r\nline two " + new string('x', 500);

        await Create().OnPermanentFailureAsync(Message(body: """{"orderId":"ORD-1","secret":"do-not-leak"}"""), new PermanentIntegrationException(longReason), CancellationToken.None);

        var failure = RecordingEventPublisher.As<IntegrationFailureEvent>(Assert.Single(_publisher.Events).Payload);
        Assert.DoesNotContain('\n', failure.Reason);
        Assert.True(failure.Reason.Length <= 303);
        Assert.DoesNotContain("do-not-leak", JsonSerializer.Serialize(failure), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"orderId":42}""")]
    [InlineData("""{"other":"x"}""")]
    public async Task AnUnreadableOrForeignBodyJustMeansNoOrderId(string body)
    {
        await Create().OnPermanentFailureAsync(Message(body: body), new PermanentIntegrationException("bad"), CancellationToken.None);

        Assert.Null(RecordingEventPublisher.As<IntegrationFailureEvent>(Assert.Single(_publisher.Events).Payload).OrderId);
    }
}

public class NotificationDispatcherTests
{
    private static NotificationDispatcher Create(bool enabled = true, TimeSpan? timeout = null) =>
        new(new NotificationOptions { Enabled = enabled, PublishTimeout = timeout ?? TimeSpan.FromSeconds(5) }, NullLogger<NotificationDispatcher>.Instance);

    [Fact]
    public async Task EnqueueReturnsAtOnceEvenWhenTheWorkIsSlow()
    {
        var dispatcher = Create();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await dispatcher.StartAsync(CancellationToken.None);

        dispatcher.Enqueue(async _ =>
        {
            await release.Task;
            ran.SetResult();
        });
        Assert.False(ran.Task.IsCompleted); // the caller (the message handler) did not wait for it

        release.SetResult();
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ADisabledDispatcherDropsEverything()
    {
        var dispatcher = Create(enabled: false);
        await dispatcher.StartAsync(CancellationToken.None);
        var ran = false;

        dispatcher.Enqueue(_ =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        await Task.Delay(100);
        await dispatcher.StopAsync(CancellationToken.None);

        Assert.False(ran);
    }

    [Fact]
    public async Task AFailingNotificationDoesNotStopTheNextOne()
    {
        var dispatcher = Create();
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await dispatcher.StartAsync(CancellationToken.None);

        dispatcher.Enqueue(_ => throw new InvalidOperationException("boom"));
        dispatcher.Enqueue(_ =>
        {
            second.SetResult();
            return Task.CompletedTask;
        });

        await second.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task ASlowPublishIsGivenUpOnAfterTheDeadlineSoTheQueueKeepsMoving()
    {
        var dispatcher = Create(timeout: TimeSpan.FromMilliseconds(100));
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await dispatcher.StartAsync(CancellationToken.None);

        dispatcher.Enqueue(async ct =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.SetResult();
                throw;
            }
        });
        dispatcher.Enqueue(_ =>
        {
            next.SetResult();
            return Task.CompletedTask;
        });

        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await next.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await dispatcher.StopAsync(CancellationToken.None);
    }
}

/// <summary>The Logic App definitions are JSON nobody compiles: guard them against drifting from the events and the Bicep.</summary>
public partial class LogicAppDefinitionTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
        // From the test binaries, or (when they are built elsewhere, e.g. a shared artifacts folder) from this source file.
        foreach (var start in new[] { AppContext.BaseDirectory, Path.GetDirectoryName(sourceFile)! })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EnterpriseIntegrationHub.slnx")))
            {
                dir = dir.Parent;
            }

            if (dir is not null)
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }

    private static JsonElement Load(string file) =>
        JsonElement.Parse(File.ReadAllText(Path.Combine(Root, "infra", "logicapps", file)));

    private static string RawText(string file) => File.ReadAllText(Path.Combine(Root, "infra", "logicapps", file));

    public static TheoryData<string, string, string, Type> Workflows => new()
    {
        { "error-notification.workflow.json", "Parse_event", "error-notification", typeof(IntegrationFailureEvent) },
        { "escalation.workflow.json", "Parse_escalation", "escalation", typeof(IntegrationEscalationEvent) },
    };

    [Theory]
    [MemberData(nameof(Workflows))]
    public void EveryActionRunsAfterAnActionThatExists(string file, string parse, string subscription, Type eventType)
    {
        var actions = Load(file).GetProperty("actions");
        var names = actions.EnumerateObject().Select(a => a.Name).ToHashSet();

        foreach (var action in actions.EnumerateObject())
        {
            foreach (var dependency in action.Value.GetProperty("runAfter").EnumerateObject())
            {
                Assert.Contains(dependency.Name, names);
            }
        }

        Assert.Contains(parse, names);
        Assert.NotNull(subscription);
        Assert.NotNull(eventType);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void EveryReferenceInsideTheWorkflowResolves(string file, string parse, string subscription, Type eventType)
    {
        var text = RawText(file);
        var definition = Load(file);
        var actions = definition.GetProperty("actions").EnumerateObject().Select(a => a.Name).ToHashSet();
        var parameters = definition.GetProperty("parameters").EnumerateObject().Select(p => p.Name).ToHashSet();

        foreach (Match m in BodyReference().Matches(text))
        {
            Assert.Contains(m.Groups[1].Value, actions);
        }

        foreach (Match m in ActionsReference().Matches(text))
        {
            Assert.Contains(m.Groups[1].Value, actions);
        }

        foreach (Match m in ParameterReference().Matches(text))
        {
            Assert.Contains(m.Groups[1].Value, parameters);
        }

        Assert.NotNull(parse);
        Assert.NotNull(subscription);
        Assert.NotNull(eventType);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void TheParsedFieldsAreExactlyTheFieldsThePublisherWrites(string file, string parse, string subscription, Type eventType)
    {
        var schemaFields = Load(file).GetProperty("actions").GetProperty(parse).GetProperty("inputs").GetProperty("schema").GetProperty("properties")
            .EnumerateObject().Select(p => p.Name).Order().ToList();
        var published = eventType.GetProperties().Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name)).Order().ToList();

        Assert.Equal(published, schemaFields);

        // ...and every field the messages quote exists in that schema.
        foreach (Match m in FieldReference(parse).Matches(RawText(file)))
        {
            Assert.Contains(m.Groups[1].Value, schemaFields);
        }

        Assert.NotNull(subscription);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void TheTriggerReadsTheTopicAndSubscriptionThatBicepCreates(string file, string parse, string subscription, Type eventType)
    {
        var trigger = Load(file).GetProperty("triggers").EnumerateObject().Single().Value;
        var path = trigger.GetProperty("inputs").GetProperty("path").GetString()!;
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));

        Assert.Contains($"encodeURIComponent('{Topics.IntegrationFailures}')", path, StringComparison.Ordinal);
        Assert.Contains($"encodeURIComponent('{subscription}')", path, StringComparison.Ordinal);
        Assert.Contains($"name: '{Topics.IntegrationFailures}'", bicep, StringComparison.Ordinal);
        Assert.Contains($"name: '{subscription}'", bicep, StringComparison.Ordinal);
        Assert.NotNull(parse);
        Assert.NotNull(eventType);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void AMessageIsOnlyCompletedAfterANotificationWasDelivered(string file, string parse, string subscription, Type eventType)
    {
        var definition = Load(file);
        var trigger = definition.GetProperty("triggers").EnumerateObject().Single().Value;
        Assert.EndsWith("/messages/head/peek", trigger.GetProperty("inputs").GetProperty("path").GetString(), StringComparison.Ordinal); // peek-lock, not auto-complete

        var decision = definition.GetProperty("actions").GetProperty("If_any_channel_delivered");
        var condition = decision.GetProperty("expression").GetRawText();
        Assert.Contains("actions('Post_to_Teams')", condition, StringComparison.Ordinal);
        Assert.Contains("actions('Send_email')", condition, StringComparison.Ordinal);

        var complete = decision.GetProperty("actions").GetProperty("Complete_the_message").GetProperty("inputs");
        Assert.Equal("delete", complete.GetProperty("method").GetString());
        Assert.EndsWith("/messages/complete", complete.GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Contains("LockToken", complete.GetProperty("queries").GetProperty("lockToken").GetString(), StringComparison.Ordinal);

        // Nothing delivered: fail the run and leave the message locked, so it is redelivered rather than lost.
        Assert.Equal("Terminate", decision.GetProperty("else").GetProperty("actions").GetProperty("Leave_for_redelivery").GetProperty("type").GetString());
        Assert.NotNull(parse);
        Assert.NotNull(subscription);
        Assert.NotNull(eventType);
    }

    [Theory]
    [MemberData(nameof(Workflows))]
    public void BothChannelsRetryAndTheLockOutlastsTheRetries(string file, string parse, string subscription, Type eventType)
    {
        var actions = Load(file).GetProperty("actions");
        var worstCase = TimeSpan.Zero;
        foreach (var name in new[] { "Post_to_Teams", "Send_email" })
        {
            var retry = actions.GetProperty(name).GetProperty("inputs").GetProperty("retryPolicy");
            Assert.Equal("exponential", retry.GetProperty("type").GetString());
            var attempt = retry.GetProperty("count").GetInt32() * System.Xml.XmlConvert.ToTimeSpan(retry.GetProperty("maximumInterval").GetString()!);
            worstCase = attempt > worstCase ? attempt : worstCase;
        }

        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));
        var lock_ = System.Xml.XmlConvert.ToTimeSpan(LockDuration().Match(bicep).Groups[1].Value);
        Assert.True(worstCase < lock_, $"Retries may take {worstCase} but the subscription lock is {lock_}.");
        Assert.NotNull(parse);
        Assert.NotNull(subscription);
        Assert.NotNull(eventType);
    }

    [Fact]
    public void TheNotifierAssumesTheQueueMaxDeliveryCountBicepConfigures()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));
        var queue = Regex.Match(bicep, @"name: 'integration-queue'[\s\S]*?maxDeliveryCount: (\d+)");

        Assert.True(queue.Success);
        Assert.Equal(new NotificationOptions().MaxDeliveryCount, int.Parse(queue.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheFailuresTopicAndItsSubscriptionsExistOnlyWhenTheLogicAppsAreDeployed()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));

        foreach (var resource in new[] { "integrationFailuresTopic", "errorNotificationSubscription", "escalationSubscription", "integrationFailuresSender" })
        {
            Assert.Matches($@"resource {resource} '[^']+' = if \(deployLogicApps\) \{{", bicep);
        }
    }

    [Fact]
    public void EachSubscriptionIsFilteredOnTheEventTypeItsPublisherUses()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));

        Assert.Contains($"eventType = \\'{EventTypes.IntegrationFailed}\\'", bicep, StringComparison.Ordinal);
        Assert.Contains($"eventType = \\'{EventTypes.IntegrationEscalated}\\'", bicep, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"lockDuration: '(PT[0-9A-Z]+)'")]
    private static partial Regex LockDuration();

    [GeneratedRegex(@"body\('([^']+)'\)")]
    private static partial Regex BodyReference();

    [GeneratedRegex(@"actions\('([^']+)'\)")]
    private static partial Regex ActionsReference();

    [GeneratedRegex(@"parameters\('([^']+)'\)")]
    private static partial Regex ParameterReference();

    private static Regex FieldReference(string parse) => new($@"body\('{parse}'\)\?\['([^']+)'\]");
}

public class IntegrationMetricsTests
{
    [Theory]
    [InlineData("OrderCreated", "OrderCreated")]
    [InlineData("CustomerUpdated", "CustomerUpdated")]
    [InlineData("order-4711-created", "other")]
    [InlineData("", "other")]
    public void EventTypeTagsAreBoundedByAKnownList(string eventType, string expected) =>
        Assert.Equal(expected, IntegrationSvc::IntegrationService.Messaging.IntegrationMetrics.TagFor(eventType));
}

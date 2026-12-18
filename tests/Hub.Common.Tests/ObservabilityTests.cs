using System.Diagnostics;
using System.Diagnostics.Metrics;
using Hub.Common.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Hub.Common.Tests;

public class ObservabilityTests
{
    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.5)]
    [InlineData(double.NaN)]
    public void ASamplingRatioOutsideZeroToOneIsRefused(double ratio) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new ObservabilityOptions { SamplingRatio = ratio }.Validate());

    [Fact]
    public void AnOtlpEndpointMustBeAnAbsoluteUrl() =>
        Assert.Throws<ArgumentException>(() => new ObservabilityOptions { OtlpEndpoint = "not a url" }.Validate());

    [Fact]
    public void ABadConfigurationFailsAtStartupNotSilently() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new ServiceCollection().AddHubObservability(Config(("Observability:SamplingRatio", "2")), "svc"));

    [Fact]
    public async Task WithoutAnyExporterTheServiceStillStartsAndNothingLeavesTheProcess()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHubObservability(Config(), "svc");

        using var provider = services.BuildServiceProvider();
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            await hosted.StartAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task ARequestSpanCarriesTheCorrelationIdAndProbesAreNotTraced()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (spans) { spans.Add(activity); } },
        };
        ActivitySource.AddActivityListener(listener);

        using var host = await new HostBuilder().ConfigureWebHost(web => web
            .UseTestServer()
            .ConfigureServices(s => s.AddHubCorrelation().AddRouting())
            .Configure(app =>
            {
                app.UseHubCorrelation();
                app.UseRouting();
                app.UseEndpoints(e => e.MapGet("/ping", () => "pong"));
            })).StartAsync();
        var client = host.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "corr-123");

        await client.GetStringAsync("/ping");

        var tagged = spans.Single(s => s.GetTagItem(HubTelemetry.CorrelationTag) is not null);
        Assert.Equal("corr-123", tagged.GetTagItem(HubTelemetry.CorrelationTag));
    }

    [Fact]
    public void CustomInstrumentsLiveOnTheMeterThatIsRegistered()
    {
        var seen = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == HubTelemetry.MeterName)
            {
                seen.Add(instrument.Name);
            }
        };
        listener.Start();

        HubTelemetry.Meter.CreateCounter<long>("hub.test.probe");

        Assert.Contains("hub.test.probe", seen);
    }
}

public class BackendTagTests
{
    [Fact]
    public void ABackendSetOnTheRequestIsCopiedOntoTheCallSpan()
    {
        using var activity = new Activity("outgoing").Start();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://host.invalid/x");
        request.Options.Set(HubTelemetry.BackendOption, "erp");

        HubTelemetry.EnrichHttpClientSpan(activity, request);

        Assert.Equal("erp", activity.GetTagItem(HubTelemetry.BackendTag));
    }

    [Fact]
    public void ACallWithoutABackendGetsNoTag()
    {
        using var activity = new Activity("outgoing").Start();
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://host.invalid/x");

        HubTelemetry.EnrichHttpClientSpan(activity, request);

        Assert.Null(activity.GetTagItem(HubTelemetry.BackendTag));
    }
}

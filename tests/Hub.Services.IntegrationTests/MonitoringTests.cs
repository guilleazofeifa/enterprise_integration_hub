using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Hub.Services.IntegrationTests;

/// <summary>
/// The Grafana dashboards and Azure Monitor alerts are JSON/Bicep nobody compiles against the code. These tests keep them from drifting:
/// a renamed metric or outcome would otherwise leave an empty panel nobody notices until an incident.
/// </summary>
public partial class MonitoringTests
{
    private static readonly string Root = FindRoot();

    private static readonly string[] AllDashboards = ["api", "messaging", "integration"];
    private static readonly string[] ServiceBusMetrics = ["ActiveMessages", "DeadletteredMessages"];

    public static TheoryData<string> Dashboards => new() { "api", "messaging", "integration" };

    private static string FindRoot([System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "")
    {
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

    private static JsonElement Load(string name) =>
        JsonElement.Parse(File.ReadAllText(Path.Combine(Root, "infra", "grafana", $"{name}.dashboard.json")));

    private static IEnumerable<string> Queries(JsonElement dashboard) =>
        dashboard.GetProperty("panels").EnumerateArray()
            .SelectMany(p => p.GetProperty("targets").EnumerateArray())
            .Select(t => t.TryGetProperty("azureLogAnalytics", out var la) ? la.GetProperty("query").GetString()! : string.Empty)
            .Where(q => q.Length > 0);

    [Theory]
    [MemberData(nameof(Dashboards))]
    public void EveryDashboardHasAUniqueUidAndPanelsWithDistinctIds(string name)
    {
        var dashboard = Load(name);

        Assert.Equal($"hub-{name}", dashboard.GetProperty("uid").GetString());
        var ids = dashboard.GetProperty("panels").EnumerateArray().Select(p => p.GetProperty("id").GetInt32()).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.NotEmpty(ids);
    }

    [Fact]
    public void TheCustomMetricsTheDashboardsQueryAreTheOnesTheCodeEmits()
    {
        var source = File.ReadAllText(Path.Combine(Root, "src", "services", "IntegrationService", "Messaging", "IntegrationMetrics.cs"));
        var emitted = MetricName().Matches(source).Select(m => m.Groups[1].Value).ToHashSet();
        var queried = AllDashboards
            .SelectMany(n => Queries(Load(n)))
            .SelectMany(q => QueriedMetric().Matches(q).Select(m => m.Groups[1].Value))
            .ToHashSet();

        Assert.NotEmpty(queried);
        Assert.Subset(emitted, queried);
    }

    [Fact]
    public void TheRetryPanelUsesAnOutcomeTheConsumerRecords()
    {
        var source = File.ReadAllText(Path.Combine(Root, "src", "services", "IntegrationService", "Messaging", "IntegrationMetrics.cs"));
        var outcomes = Outcome().Matches(source).Select(m => m.Groups[1].Value).ToHashSet();
        var used = Queries(Load("messaging")).SelectMany(q => OutcomeFilter().Matches(q).Select(m => m.Groups[1].Value));

        Assert.All(used, outcome => Assert.Contains(outcome, outcomes));
    }

    [Fact]
    public void ServiceNamesInQueriesAreServicesThatExist()
    {
        // Every service names itself in its AddHubObservability call; that is the AppRoleName telemetry carries.
        var known = Directory.EnumerateFiles(Path.Combine(Root, "src"), "Program.cs", SearchOption.AllDirectories)
            .SelectMany(file => RegisteredService().Matches(File.ReadAllText(file)).Select(m => m.Groups[1].Value))
            .ToHashSet();
        var checkedNames = new List<string>();
        foreach (var query in AllDashboards.SelectMany(n => Queries(Load(n))).Append(File.ReadAllText(Path.Combine(Root, "infra", "aks", "monitoring.bicep"))))
        {
            checkedNames.AddRange(AppRole().Matches(query).Select(m => m.Groups[1].Value));
        }

        Assert.Contains("integration-service", known);
        Assert.NotEmpty(checkedNames); // the guard must actually check something
        Assert.Subset(known, checkedNames.ToHashSet());
    }

    [Fact]
    public void ErpCallsAreFoundByTheBackendTagTheClientSetsNotByHostName()
    {
        var tag = HubTelemetryTag().Match(File.ReadAllText(Path.Combine(Root, "src", "shared", "Hub.Common", "Observability", "HubTelemetry.cs"))).Groups[1].Value;
        var client = File.ReadAllText(Path.Combine(Root, "src", "services", "IntegrationService", "Erp", "ErpClient.cs"));
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "monitoring.bicep"));
        var erpQueries = AllDashboards.SelectMany(n => Queries(Load(n))).Where(q => q.Contains("AppDependencies", StringComparison.Ordinal)).ToList();

        Assert.Equal("hub.backend", tag);
        Assert.Contains("BackendOption, \"erp\"", client, StringComparison.Ordinal);
        Assert.Contains($"Properties[\"{tag}\"]) == \"erp\"", bicep, StringComparison.Ordinal);
        Assert.All(erpQueries, q => Assert.DoesNotContain("Target has", q, StringComparison.Ordinal));
    }

    [Fact]
    public void ApiErrorsCountServerErrorsOnlyAndLeaveTheMockOut()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "monitoring.bicep"));
        var panels = AllDashboards.SelectMany(n => Queries(Load(n))).Where(q => q.Contains("AppRequests", StringComparison.Ordinal) && q.Contains("ErrorRate", StringComparison.Ordinal));

        Assert.Contains("toint(ResultCode) >= 500", bicep, StringComparison.Ordinal);
        Assert.DoesNotContain("Success == false", bicep, StringComparison.Ordinal);
        Assert.All(panels, q => Assert.Contains("toint(ResultCode) >= 500", q, StringComparison.Ordinal));
    }

    [Fact]
    public void TheGrafanaNameCannotLoseItsHashOrEndWithAHyphen()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "monitoring.bicep"));

        Assert.Contains("take(uniqueString(resourceGroup().id), 12)", bicep, StringComparison.Ordinal);
        Assert.DoesNotContain("take('graf-", bicep, StringComparison.Ordinal);
    }

    [Fact]
    public void TheServiceBusMetricsOnTheMessagingDashboardAreTheOnesTheAlertsWatch()
    {
        var bicep = File.ReadAllText(Path.Combine(Root, "infra", "aks", "monitoring.bicep"));
        var panels = Load("messaging").GetProperty("panels").EnumerateArray()
            .Select(p => p.GetProperty("targets")[0])
            .Where(t => t.TryGetProperty("azureMonitor", out _))
            .Select(t => t.GetProperty("azureMonitor").GetProperty("metricName").GetString()!)
            .ToList();

        Assert.Equal(ServiceBusMetrics, panels);
        Assert.All(panels, metric => Assert.Contains($"metricName: '{metric}'", bicep, StringComparison.Ordinal));
    }

    [Fact]
    public void MonitoringIsOnlyDeployedWhenItsSettingsAreGiven()
    {
        var main = File.ReadAllText(Path.Combine(Root, "infra", "aks", "main.bicep"));

        Assert.Matches(@"module monitoringModule 'monitoring.bicep' = if \(monitoring != null\)", main);
        Assert.Matches(@"param monitoring monitoringSettings\?", main);
        Assert.Matches(@"@minLength\(3\)\s+alertEmail: string", main);
        Assert.Matches(@"alertEmail: monitoring!\.alertEmail", main);
    }

    [GeneratedRegex("\"(hub\\.[a-z.]+)\"")]
    private static partial Regex MetricName();

    [GeneratedRegex("Name == \"(hub\\.[a-z.]+)\"")]
    private static partial Regex QueriedMetric();

    [GeneratedRegex("public const string \\w+ = \"([a-z_]+)\";")]
    private static partial Regex Outcome();

    [GeneratedRegex("outcome == \"([a-z_]+)\"")]
    private static partial Regex OutcomeFilter();

    [GeneratedRegex("AddHubObservability\\([^,]+, \"([a-z-]+)\"\\)")]
    private static partial Regex RegisteredService();

    [GeneratedRegex("public const string BackendTag = \"([a-z.]+)\";")]
    private static partial Regex HubTelemetryTag();

    [GeneratedRegex("AppRoleName (?:==|!=) \"([a-z-]+)\"")]
    private static partial Regex AppRole();
}

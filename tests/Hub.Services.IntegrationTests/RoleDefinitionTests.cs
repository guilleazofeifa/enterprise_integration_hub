using System.Text.RegularExpressions;
using Xunit;

namespace Hub.Services.IntegrationTests;

/// <summary>
/// Azure role ids cannot be validated offline (`what-if` accepts any GUID and the deployment fails halfway). Every id the Bicep uses must be
/// in this table, which was checked against Azure with `az role definition list --name`. Adding a role means checking it there first.
/// </summary>
public partial class RoleDefinitionTests
{
    private static readonly Dictionary<string, string> Verified = new(StringComparer.Ordinal)
    {
        ["7f951dda-4ed3-4680-a7ca-43fe172d538d"] = "AcrPull",
        ["4633458b-17de-408a-b874-0445c86b69e6"] = "Key Vault Secrets User",
        ["b1ff04bb-8a4e-4dc4-8eb5-8693973ce19b"] = "Azure Kubernetes Service RBAC Cluster Admin",
        ["3913510d-42f4-4e42-8a64-420c390055eb"] = "Monitoring Metrics Publisher",
        ["43d0d8ad-25c7-4714-9337-8ba259a9fe05"] = "Monitoring Reader",
        ["73c42c96-874c-492b-b04d-ab87d138a893"] = "Log Analytics Reader",
        ["69a216fc-b8fb-44d8-bc22-1f3c2cd27a39"] = "Azure Service Bus Data Sender",
        ["4f6d3b9b-027b-4f4c-9142-0e5a2a2247e0"] = "Azure Service Bus Data Receiver",
        // Cosmos DB built-in data-plane roles (Microsoft.DocumentDB/databaseAccounts/sqlRoleDefinitions), not Azure RBAC roles.
        ["00000000-0000-0000-0000-000000000001"] = "Cosmos DB Built-in Data Reader",
        ["00000000-0000-0000-0000-000000000002"] = "Cosmos DB Built-in Data Contributor",
    };

    private static readonly string Root = FindRoot();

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

    [Fact]
    public void EveryRoleIdInTheBicepWasVerifiedAgainstAzure()
    {
        var used = Directory.EnumerateFiles(Path.Combine(Root, "infra", "aks"), "*.bicep")
            .SelectMany(file => RoleVariable().Matches(File.ReadAllText(file)).Select(m => (File: Path.GetFileName(file), Id: m.Groups[1].Value)))
            .ToList();

        Assert.NotEmpty(used);
        Assert.All(used, role => Assert.True(Verified.ContainsKey(role.Id), $"{role.File} uses role id {role.Id}, which is not in the verified table."));
    }

    [GeneratedRegex(@"var \w+Role = '([0-9a-f-]{36})'")]
    private static partial Regex RoleVariable();
}

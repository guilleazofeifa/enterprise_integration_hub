using Hub.Common.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Hub.Common.Tests;

public class SecurityExtensionsTests
{
    [Theory]
    [InlineData("EntraId:Audience")]
    [InlineData("EntraId:TenantId")]
    public void AddHubSecurityThrowsWhenRequiredSettingIsMissing(string missingKey)
    {
        var settings = new Dictionary<string, string?>
        {
            ["EntraId:TenantId"] = "tenant",
            ["EntraId:Audience"] = "api://hub",
        };
        settings.Remove(missingKey);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddHubSecurity(configuration));
    }

    [Fact]
    public async Task AddHubSecurityRegistersAPolicyForEveryScope()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EntraId:TenantId"] = "tenant",
                ["EntraId:Audience"] = "api://hub",
            })
            .Build();
        var services = new ServiceCollection().AddLogging();
        services.AddHubSecurity(configuration);
        await using var provider = services.BuildServiceProvider();
        var policies = provider.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var scope in Scopes.All)
        {
            var policy = await policies.GetPolicyAsync(scope);
            Assert.NotNull(policy);
            Assert.Contains(policy.Requirements, r => r is ScopeRequirement s && s.Scope == scope);
            Assert.Contains(policy.Requirements, r => r is RolesAuthorizationRequirement);
        }
    }

    [Theory]
    [InlineData(Scopes.OrdersWrite, new[] { "Administrator", "Operator" })]
    [InlineData(Scopes.CustomersWrite, new[] { "Administrator", "Operator" })]
    [InlineData(Scopes.OrdersRead, new[] { "Administrator", "Operator", "Viewer" })]
    [InlineData(Scopes.CustomersRead, new[] { "Administrator", "Operator", "Viewer" })]
    public void RolePolicyMatchesTheRoleMatrix(string scope, string[] expected)
    {
        Assert.Equal(expected.OrderBy(r => r), RolePolicy.AllowedRoles(scope).OrderBy(r => r));
        Assert.DoesNotContain(AppRoles.Auditor, RolePolicy.AllowedRoles(scope));
    }
}

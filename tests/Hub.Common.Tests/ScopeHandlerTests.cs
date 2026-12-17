using System.Security.Claims;
using Hub.Common.Security;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace Hub.Common.Tests;

public class ScopeHandlerTests
{
    [Theory]
    [InlineData("orders.read customers.read", "orders.read", true)]
    [InlineData("customers.read orders.write", "orders.write", true)]
    [InlineData("orders.reader", "orders.read", false)]
    [InlineData("customers.read", "orders.read", false)]
    [InlineData("", "orders.read", false)]
    [InlineData(null, "orders.read", false)]
    public async Task EvaluatesRequiredScopeFromScpClaim(string? scp, string required, bool expected)
    {
        var identity = scp is null
            ? new ClaimsIdentity("test")
            : new ClaimsIdentity([new Claim("scp", scp)], "test");
        var context = new AuthorizationHandlerContext(
            [new ScopeRequirement(required)],
            new ClaimsPrincipal(identity),
            resource: null);

        await new ScopeHandler().HandleAsync(context);

        Assert.Equal(expected, context.HasSucceeded);
    }
}

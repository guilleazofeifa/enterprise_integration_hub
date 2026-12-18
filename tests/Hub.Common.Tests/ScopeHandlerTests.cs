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

public class ApplicationTokenScopeTests
{
    private static async Task<bool> EvaluateAsync(params Claim[] claims)
    {
        var context = new AuthorizationHandlerContext(
            [new ScopeRequirement("orders.write")], new ClaimsPrincipal(new ClaimsIdentity(claims, "test")), resource: null);
        await new ScopeHandler().HandleAsync(context);
        return context.HasSucceeded;
    }

    [Fact]
    public async Task ApplicationTokenWithAnAllowedRoleAndNoScpPassesTheScopeCheck() =>
        Assert.True(await EvaluateAsync(new Claim("roles", "Operator")));

    [Fact]
    public async Task UserTokenWithAWrongScopeIsRefusedEvenWithRoles() =>
        Assert.False(await EvaluateAsync(new Claim("scp", "orders.read"), new Claim("roles", "Operator")));

    [Fact]
    public async Task ApplicationTokenWithOnlyAReadRoleCannotWrite() =>
        Assert.False(await EvaluateAsync(new Claim("roles", "Viewer")));

    [Fact]
    public async Task ApplicationTokenWithAnUnknownRoleIsRefused() =>
        Assert.False(await EvaluateAsync(new Claim("roles", "Auditor"), new Claim("roles", "Whatever")));

    [Fact]
    public async Task TokenWithNeitherScopeNorRolesIsRefused() =>
        Assert.False(await EvaluateAsync(new Claim("sub", "someone")));
}

public class WebhookSignatureTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef";
    private static readonly byte[] Body = "{\"orderId\":\"ORD-1\"}"u8.ToArray();

    [Fact]
    public void ASignatureVerifiesForTheSameTimestampAndBody() =>
        Assert.True(WebhookSignature.IsValid(Secret, 1000, Body, WebhookSignature.Sign(Secret, 1000, Body)));

    [Fact]
    public void ChangingTheBodyTheTimestampOrTheSecretInvalidatesIt()
    {
        var signature = WebhookSignature.Sign(Secret, 1000, Body);

        Assert.False(WebhookSignature.IsValid(Secret, 1000, "{\"orderId\":\"ORD-2\"}"u8, signature));
        Assert.False(WebhookSignature.IsValid(Secret, 1001, Body, signature));
        Assert.False(WebhookSignature.IsValid(Secret + "x", 1000, Body, signature));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("sha256=")]
    [InlineData("not-a-signature")]
    public void MissingOrMalformedSignaturesAreInvalid(string? signature) =>
        Assert.False(WebhookSignature.IsValid(Secret, 1000, Body, signature));
}

extern alias OrderSvc;

using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Hub.Services.IntegrationTests;

public class TokenValidationTests
{
    private const string Issuer = "https://test-issuer.example";
    private const string Audience = "8ea7d8b2-a2f9-45ac-b57a-aa66171a2b95";

    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("integration-test-signing-key-0123456789"));

    [Fact]
    public async Task OrderServiceAcceptsTokenWithRequiredScope()
    {
        using var response = await GetWhoamiAsync(CreateToken("orders.read"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceForbidsTokenWithoutRequiredScope()
    {
        using var response = await GetWhoamiAsync(CreateToken("customers.read"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceRejectsTokenWithWrongAudience()
    {
        using var response = await GetWhoamiAsync(CreateToken("orders.read", audience: "api://someone-else"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceRejectsTokenSignedWithUnknownKey()
    {
        var otherKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes("a-different-signing-key-9876543210ab"));
        using var response = await GetWhoamiAsync(CreateToken("orders.read", key: otherKey));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceForbidsTokenWithScopeButNoRole()
    {
        using var response = await GetWhoamiAsync(CreateToken("orders.read", roles: null));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceForbidsAuditorFromReadingOrders()
    {
        using var response = await GetWhoamiAsync(CreateToken("orders.read", roles: "Auditor"));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task OrderServiceAcceptsViewerWithReadScope()
    {
        using var response = await GetWhoamiAsync(CreateToken("orders.read", roles: "Viewer"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static List<Claim> BuildClaims(string scope, string? roles)
    {
        var claims = new List<Claim> { new("sub", "user-1"), new("scp", scope) };
        if (roles is not null)
        {
            claims.AddRange(roles.Split(' ').Select(role => new Claim("roles", role)));
        }

        return claims;
    }

    private static string CreateToken(string scope, string audience = Audience, SecurityKey? key = null, string? roles = "Operator") =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Expires = DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity(BuildClaims(scope, roles)),
            SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.HmacSha256),
        });

    private static async Task<HttpResponseMessage> GetWhoamiAsync(string token)
    {
        await using var factory = new WebApplicationFactory<OrderSvc::Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                {
                    var configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
                    configuration.SigningKeys.Add(SigningKey);
                    options.ConfigurationManager =
                        new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                })));

        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri("/whoami", UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.SendAsync(request);
    }
}

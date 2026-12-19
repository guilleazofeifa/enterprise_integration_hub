using Hub.Common.Cors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Hub.Common.Tests;

public class CorsExtensionsTests
{
    private const string Web = "https://web.example.com";

    private static IConfiguration Config(params string[] origins) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(origins.Select((o, i) => new KeyValuePair<string, string?>($"Cors:AllowedOrigins:{i}", o)))
            .Build();

    [Fact]
    public void DevelopmentAllowsTheAngularDevServerWhenNothingIsConfigured() =>
        Assert.Equal([CorsExtensions.DevOrigin], CorsExtensions.ResolveOrigins(Config(), new Env("Development")));

    [Fact]
    public void ProductionAllowsNoOriginWhenNothingIsConfigured() =>
        Assert.Empty(CorsExtensions.ResolveOrigins(Config(), new Env("Production")));

    [Fact]
    public void ConfiguredOriginsReplaceTheDevelopmentDefault() =>
        Assert.Equal([Web], CorsExtensions.ResolveOrigins(Config(Web), new Env("Development")));

    [Fact]
    public void OriginsAreNormalisedAndDeduplicated() =>
        Assert.Equal(
            [Web, "http://localhost:4200"],
            CorsExtensions.ResolveOrigins(Config(Web + "/", "HTTPS://WEB.example.com", "http://localhost:4200"), new Env("Production")));

    [Theory]
    [InlineData("*")]
    [InlineData("web.example.com")]
    [InlineData("https://web.example.com/app")]
    [InlineData("ftp://web.example.com")]
    [InlineData("")]
    public void ValuesThatAreNotOriginsFailAtStartup(string value) =>
        Assert.Throws<InvalidOperationException>(() => CorsExtensions.ResolveOrigins(Config(value), new Env("Production")));

    // ---- the middleware itself, on a real pipeline

    private static async Task<HttpResponseMessage> PreflightAsync(string environment, string[] origins, string origin, string method)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = environment });
        builder.WebHost.UseTestServer();
        for (var i = 0; i < origins.Length; i++)
        {
            builder.Configuration[$"Cors:AllowedOrigins:{i}"] = origins[i];
        }

        builder.AddHubCors("GET", "PUT");
        var app = builder.Build();
        app.UseHubCors();
        // A pipeline step after CORS that refuses everything, like authentication would: a preflight must never reach it.
        app.Run(ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; });
        await app.StartAsync();

        using var request = new HttpRequestMessage(HttpMethod.Options, "/orders");
        request.Headers.Add("Origin", origin);
        request.Headers.Add("Access-Control-Request-Method", method);
        request.Headers.Add("Access-Control-Request-Headers", "authorization,if-match");
        var response = await app.GetTestClient().SendAsync(request);
        await app.StopAsync();
        return response;
    }

    [Fact]
    public async Task AnAllowedOriginPassesPreflightBeforeAuthentication()
    {
        var response = await PreflightAsync("Production", [Web], Web, "PUT");

        Assert.True(response.IsSuccessStatusCode, $"Preflight answered {(int)response.StatusCode}.");
        Assert.Equal(Web, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.Contains("if-match", string.Join(",", response.Headers.GetValues("Access-Control-Allow-Headers")), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnotherOriginGetsNoCorsHeaders()
    {
        var response = await PreflightAsync("Production", [Web], "https://evil.example.com", "PUT");

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task AMethodTheServiceDoesNotServeIsRefusedAtPreflight()
    {
        var response = await PreflightAsync("Production", [Web], Web, "DELETE");

        // ASP.NET Core still answers 204, but lists only the methods the service serves: the browser refuses the rest.
        var methods = string.Join(",", response.Headers.GetValues("Access-Control-Allow-Methods"));
        Assert.Equal("GET,PUT", methods);
    }

    [Fact]
    public async Task ProductionWithNothingConfiguredIsClosed()
    {
        var response = await PreflightAsync("Production", [], CorsExtensions.DevOrigin, "GET");

        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task DevelopmentWithNothingConfiguredAllowsTheDevServer()
    {
        var response = await PreflightAsync("Development", [], CorsExtensions.DevOrigin, "GET");

        Assert.Equal(CorsExtensions.DevOrigin, response.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    private sealed class Env(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "test";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

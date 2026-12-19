using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Hub.Common.Cors;

/// <summary>
/// CORS for browser clients (the web app). Off unless origins are configured, so a service never answers cross-origin
/// requests by accident: set <c>Cors:AllowedOrigins</c> (environment: <c>Cors__AllowedOrigins__0</c>, <c>__1</c>, ...).
/// In Development, with nothing configured, the Angular dev server (<c>http://localhost:4200</c>) is allowed.
/// </summary>
public static class CorsExtensions
{
    public const string SectionName = "Cors:AllowedOrigins";
    public const string DevOrigin = "http://localhost:4200";
    private const string PolicyName = "hub-web";

    /// <param name="methods">The HTTP methods this service really serves to browsers; anything else is refused at preflight.</param>
    public static WebApplicationBuilder AddHubCors(this WebApplicationBuilder builder, params string[] methods)
    {
        var origins = ResolveOrigins(builder.Configuration, builder.Environment);
        if (origins.Length > 0)
        {
            builder.Services.AddCors(o => o.AddPolicy(PolicyName, p => p
                .WithOrigins(origins)
                .AllowAnyHeader()
                .WithMethods(methods)));
        }

        return builder;
    }

    /// <summary>Call before authentication: a preflight (OPTIONS) carries no token and must not be answered with 401.</summary>
    public static WebApplication UseHubCors(this WebApplication app)
    {
        if (ResolveOrigins(app.Configuration, app.Environment).Length > 0)
        {
            app.UseCors(PolicyName);
        }

        return app;
    }

    /// <summary>The configured origins, validated and normalised; throws at startup on a value that cannot be an origin.</summary>
    public static string[] ResolveOrigins(IConfiguration configuration, IHostEnvironment environment)
    {
        var configured = configuration.GetSection(SectionName).Get<string[]>() ?? [];
        if (configured.Length == 0)
        {
            return environment.IsDevelopment() ? [DevOrigin] : [];
        }

        return configured.Select(Normalise).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Normalise(string value)
    {
        // "*" is refused on purpose: list the origins that may call the API.
        if (!Uri.TryCreate(value?.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https")
            || uri.AbsolutePath != "/"
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new InvalidOperationException(
                $"{SectionName} must list origins like 'https://app.example.com' (scheme, host, optional port; no path and no '*'). Got '{value}'.");
        }

        return uri.GetLeftPart(UriPartial.Authority);
    }
}

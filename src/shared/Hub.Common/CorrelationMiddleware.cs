using System.Diagnostics;
using Hub.Common.Observability;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Hub.Common;

/// <summary>Gives code that is not request-aware (publishers, background work started by a request) the current correlation id.</summary>
public interface ICorrelationAccessor
{
    /// <summary>The current request's correlation id, or null outside a request.</summary>
    string? Current { get; }
}

internal sealed class HttpCorrelationAccessor(IHttpContextAccessor http) : ICorrelationAccessor
{
    public string? Current => http.HttpContext?.Items[CorrelationMiddleware.ItemKey] as string;
}

public static class CorrelationExtensions
{
    public static IServiceCollection AddHubCorrelation(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton<ICorrelationAccessor, HttpCorrelationAccessor>();
        return services;
    }

    /// <summary>
    /// Resolves <c>X-Correlation-Id</c> (generating one when missing or malformed), echoes it on the response and
    /// adds it to the logging scope so every log line of the request carries it.
    /// </summary>
    public static IApplicationBuilder UseHubCorrelation(this IApplicationBuilder app) =>
        app.UseMiddleware<CorrelationMiddleware>();
}

internal sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    internal const string ItemKey = "Hub.CorrelationId";

    public async Task InvokeAsync(HttpContext context)
    {
        var id = CorrelationId.Resolve(context.Request.Headers[CorrelationId.HeaderName].FirstOrDefault());
        context.Items[ItemKey] = id;
        Activity.Current?.SetTag(HubTelemetry.CorrelationTag, id); // the request span: a support ticket's id finds the trace
        context.Response.OnStarting(() =>
        {
            context.Response.Headers[CorrelationId.HeaderName] = id;
            return Task.CompletedTask;
        });

        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
        {
            await next(context);
        }
    }
}

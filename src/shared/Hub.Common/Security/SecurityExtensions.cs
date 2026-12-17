using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Hub.Common.Security;

public static class SecurityExtensions
{
    public const string SectionName = "EntraId";

    public static IServiceCollection AddHubSecurity(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var tenantId = section["TenantId"]
            ?? throw new InvalidOperationException($"{SectionName}:TenantId is required.");
        var audience = section["Audience"]
            ?? throw new InvalidOperationException($"{SectionName}:Audience is required.");

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.Authority = $"https://login.microsoftonline.com/{tenantId}/v2.0";
                options.Audience = audience;
                options.MapInboundClaims = false;
                // Entra puts app roles in the "roles" claim; with inbound mapping off IsInRole needs this.
                options.TokenValidationParameters.RoleClaimType = "roles";
                options.TokenValidationParameters.NameClaimType = "name";
            });

        services.AddAuthorization(options =>
        {
            foreach (var scope in Scopes.All)
            {
                options.AddPolicy(scope, policy =>
                {
                    policy.RequireAuthenticatedUser();
                    policy.Requirements.Add(new ScopeRequirement(scope));
                    policy.RequireRole(RolePolicy.AllowedRoles(scope));
                });
            }
        });
        services.AddSingleton<IAuthorizationHandler, ScopeHandler>();

        return services;
    }
}

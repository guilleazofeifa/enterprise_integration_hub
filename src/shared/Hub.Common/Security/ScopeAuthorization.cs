using Microsoft.AspNetCore.Authorization;

namespace Hub.Common.Security;

public sealed record ScopeRequirement(string Scope) : IAuthorizationRequirement;

/// <summary>
/// Delegated (user) tokens must carry the scope in <c>scp</c>. Application tokens (workload identity, client credentials: the
/// Callback Function calling the Order Service) never have an <c>scp</c> claim; Entra authorizes them through app roles,
/// so a token with no <c>scp</c> passes the scope check only through a role that allows this scope (<see cref="RolePolicy.AllowedRoles"/>). A token that has <c>scp</c> but
/// not the right scope is always refused.
/// </summary>
public sealed class ScopeHandler : AuthorizationHandler<ScopeRequirement>
{
    private const string ScopeClaim = "scp";
    private const string RolesClaim = "roles";

    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ScopeRequirement requirement)
    {
        var scopeClaims = context.User.FindAll(ScopeClaim).ToList();
        if (scopeClaims.Count == 0)
        {
            // Application token: authorized by app role alone, and only by a role this scope actually allows.
            var allowed = RolePolicy.AllowedRoles(requirement.Scope);
            if (context.User.FindAll(RolesClaim).Any(role => allowed.Contains(role.Value, StringComparer.Ordinal)))
            {
                context.Succeed(requirement);
            }

            return Task.CompletedTask;
        }


        var granted = scopeClaims.SelectMany(claim => claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (granted.Contains(requirement.Scope, StringComparer.Ordinal))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

namespace Hub.Common.Security;

public static class Scopes
{
    public const string OrdersRead = "orders.read";
    public const string OrdersWrite = "orders.write";
    public const string CustomersRead = "customers.read";
    public const string CustomersWrite = "customers.write";

    public static readonly IReadOnlyList<string> All = [OrdersRead, OrdersWrite, CustomersRead, CustomersWrite];
}

public static class AppRoles
{
    public const string Administrator = "Administrator";
    public const string Operator = "Operator";
    public const string Viewer = "Viewer";
    public const string Auditor = "Auditor";
}

/// <summary>
/// Roles allowed to use each scope. A request needs both the scope and one of these roles:
/// scopes are consented to by users, so they alone must not grant access.
/// </summary>
public static class RolePolicy
{
    private static readonly string[] Readers = [AppRoles.Administrator, AppRoles.Operator, AppRoles.Viewer];
    private static readonly string[] Writers = [AppRoles.Administrator, AppRoles.Operator];

    public static IReadOnlyList<string> AllowedRoles(string scope) => scope switch
    {
        Scopes.OrdersRead or Scopes.CustomersRead => Readers,
        Scopes.OrdersWrite or Scopes.CustomersWrite => Writers,
        _ => throw new ArgumentOutOfRangeException(nameof(scope), scope, "Unknown scope."),
    };
}

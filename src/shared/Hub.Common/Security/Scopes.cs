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

using System.Text.RegularExpressions;

namespace Hub.Common;

public static partial class CorrelationId
{
    public const string HeaderName = "X-Correlation-Id";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex ValidPattern();

    public static string Resolve(string? incoming) =>
        !string.IsNullOrEmpty(incoming) && ValidPattern().IsMatch(incoming)
            ? incoming
            : Guid.NewGuid().ToString("N");
}

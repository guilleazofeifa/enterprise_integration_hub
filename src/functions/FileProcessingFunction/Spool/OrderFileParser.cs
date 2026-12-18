using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Hub.Messaging.Contracts;

namespace FileProcessingFunction.Spool;

public sealed record RowError(int Line, string Message);

public sealed record ParsedRow(int Line, OrderEvent Order);

/// <summary>Rows that can be sent, rows that cannot (with the reason), or <see cref="FileError"/> when the whole file is unusable.</summary>
public sealed record ParsedFile(IReadOnlyList<ParsedRow> Rows, IReadOnlyList<RowError> Errors, string? FileError);

/// <summary>
/// Reads the legacy system's order file: UTF-8 CSV with a header containing <c>orderId,customerId,status,amount</c> and optionally
/// <c>occurredAt</c> (ISO 8601 with an offset; the file's modification time is used when absent). Lines end with CRLF, LF or CR. Quoted fields (commas, doubled quotes) are supported; a line break inside quotes is not: a record is one physical line, so such a row is reported as malformed on each of its lines. Bad rows are
/// reported and skipped; they never stop the good ones.
/// </summary>
public static partial class OrderFileParser
{
    private static readonly string[] Required = ["orderId", "customerId", "status", "amount"];
    private static readonly string[] Statuses = ["Pending", "Completed", "Failed"];
    private const decimal MaxAmount = 1_000_000_000m;

    public static ParsedFile Parse(ReadOnlySpan<byte> content, DateTimeOffset defaultOccurredAt, int maxRows)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(content);
        }
        catch (DecoderFallbackException)
        {
            return Fail("The file is not valid UTF-8.");
        }

        var lines = text.TrimStart('﻿').Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        var headerIndex = Array.FindIndex(lines, l => !string.IsNullOrWhiteSpace(l));
        if (headerIndex < 0)
        {
            return Fail("The file is empty.");
        }

        var header = SplitCsv(lines[headerIndex].TrimEnd('\r'))?.Select(h => h.Trim()).ToList();
        if (header is null)
        {
            return Fail("The header row is malformed.");
        }

        var column = Required.ToDictionary(name => name, name => header.FindIndex(h => h.Equals(name, StringComparison.OrdinalIgnoreCase)));
        if (column.Values.Any(i => i < 0))
        {
            return Fail($"The header must contain {string.Join(", ", Required)}.");
        }

        var occurredColumn = header.FindIndex(h => h.Equals("occurredAt", StringComparison.OrdinalIgnoreCase));

        var rows = new List<ParsedRow>();
        var errors = new List<RowError>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = headerIndex + 1; i < lines.Length; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var line = i + 1;
            if (rows.Count + errors.Count >= maxRows)
            {
                return Fail($"The file has more than {maxRows} rows.");
            }

            var fields = SplitCsv(raw);
            if (fields is null || fields.Count != header.Count)
            {
                errors.Add(new(line, $"Expected {header.Count} fields."));
                continue;
            }

            var orderId = fields[column["orderId"]].Trim();
            var customerId = fields[column["customerId"]].Trim();
            var status = fields[column["status"]].Trim();
            var problem =
                !Identifier().IsMatch(orderId) ? "orderId must be 1-64 letters, digits, '-' or '_'."
                : !Identifier().IsMatch(customerId) ? "customerId must be 1-64 letters, digits, '-' or '_'."
                : !Statuses.Contains(status, StringComparer.Ordinal) ? $"status must be one of {string.Join(", ", Statuses)}."
                : !decimal.TryParse(fields[column["amount"]].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount) || amount <= 0 || amount > MaxAmount
                    ? "amount must be a positive number (dot as decimal separator)."
                : null;
            if (problem is not null)
            {
                errors.Add(new(line, problem));
                continue;
            }

            if (seen.TryGetValue(orderId, out var firstLine))
            {
                // Two rows for one order in one file would race each other in the queue: refuse the later one.
                errors.Add(new(line, $"Duplicate orderId (first seen on line {firstLine})."));
                continue;
            }

            var occurredAt = defaultOccurredAt;
            if (occurredColumn >= 0 && !string.IsNullOrWhiteSpace(fields[occurredColumn])
                && !TryParseOccurredAt(fields[occurredColumn].Trim(), out occurredAt))
            {
                errors.Add(new(line, "occurredAt must be an ISO 8601 date and time with an offset, e.g. 2026-01-02T03:04:05Z."));
                continue;
            }

            seen[orderId] = line;
            rows.Add(new(line, new OrderEvent(orderId, customerId, status, decimal.Parse(fields[column["amount"]].Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture), occurredAt)));
        }

        return rows.Count + errors.Count == 0 ? Fail("The file has a header but no rows.") : new(rows, errors, null);
    }

    /// <summary>Splits one CSV record; null when a quote is left open.</summary>
    public static List<string>? SplitCsv(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    current.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"' && current.Length == 0)
            {
                quoted = true;
            }
            else if (c == ',')
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(c);
            }
        }

        if (quoted)
        {
            return null;
        }

        fields.Add(current.ToString());
        return fields;
    }

    private static bool TryParseOccurredAt(string value, out DateTimeOffset result)
    {
        // Strict: a day/month-ambiguous date or a time without an offset must not be guessed at.
        result = default;
        return IsoTimestamp().IsMatch(value) && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out result);
    }

    private static ParsedFile Fail(string message) => new([], [], message);

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?(Z|[+-]\d{2}:\d{2})$")]
    private static partial Regex IsoTimestamp();

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Identifier();
}

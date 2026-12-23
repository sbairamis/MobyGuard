using System.Globalization;
using MobyGuard.Database.Models;

namespace MobyGuard.Helpers;

/// <summary>Writes audit log entries as CSV (RFC 4180): every field quoted, CRLF line ends.</summary>
public static class AuditLogCsv
{
    private static readonly string[] Header =
        ["ID", "Time (UTC)", "Event", "Who", "Who (user ID)", "Target", "Target (user ID)", "Repository", "Actions",
         "Details", "Client IP"];

    public static async Task<int> WriteAsync(TextWriter writer, IAsyncEnumerable<AuditLog> logs, CancellationToken cancellationToken)
    {
        await WriteRowAsync(writer, Header);

        var count = 0;
        await foreach (var log in logs.WithCancellation(cancellationToken))
        {
            await WriteRowAsync(writer,
            [
                log.Id.ToString(CultureInfo.InvariantCulture),
                DateTime.SpecifyKind(log.CreatedAt, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                log.Description,
                log.Username,
                log.ActorUserId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                log.Target,
                log.TargetUserId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                log.Repository,
                log.Actions,
                log.Details,
                log.ClientIp
            ]);
            count++;
        }

        return count;
    }

    private static async Task WriteRowAsync(TextWriter writer, IReadOnlyList<string> fields)
    {
        for (var i = 0; i < fields.Count; i++)
        {
            if (i > 0)
            {
                await writer.WriteAsync(',');
            }

            await writer.WriteAsync(Field(fields[i]));
        }

        await writer.WriteAsync("\r\n");
    }

    /// <summary>
    /// Quotes a value, doubling its quotes. Usernames, repository names and details come from requests, so a value a
    /// spreadsheet would run as a formula (starting with =, +, -, @, tab or carriage return) gets a leading
    /// apostrophe, as OWASP recommends against CSV injection.
    /// </summary>
    internal static string Field(string? value)
    {
        var text = value ?? string.Empty;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}

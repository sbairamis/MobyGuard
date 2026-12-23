using System.ComponentModel.DataAnnotations;

namespace MobyGuard.Configuration;

public class AuditLogOptions
{
    /// <summary>
    /// Days an audit log entry is kept; an hourly cleanup deletes older ones. 0 keeps every entry, for servers that
    /// archive the log elsewhere.
    /// </summary>
    [Range(0, 36500, ErrorMessage = "AuditLogOptions:RetentionDays must be a number of days from 1 to 36500, or 0 to keep every entry.")]
    public int RetentionDays { get; init; } = 365;
}

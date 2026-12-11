namespace MobyGuard.Helpers;

/// <summary>
/// Makes values that come from a request or from the registry safe to write to the log (CWE-117, log forging): a
/// username or repository name containing a line break could otherwise start what looks like a separate log entry.
/// </summary>
public static class LogSanitizer
{
    public static string Clean(string? value)
        => (value ?? string.Empty)
            .Replace("\r", string.Empty)
            .Replace("\n", string.Empty)
            .Replace("\u0085", string.Empty)
            .Replace("\u2028", string.Empty)
            .Replace("\u2029", string.Empty);
}

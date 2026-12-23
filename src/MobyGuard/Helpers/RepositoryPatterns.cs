using System.Text.RegularExpressions;

namespace MobyGuard.Helpers;

/// <summary>
/// Repository and username patterns used by permissions, retention policies and notifications: validation,
/// normalization and matching. A repository pattern is "*", "namespace/*" or an exact name; several can be
/// combined with commas. A username pattern is a name or a prefix ending in "*".
/// </summary>
public static partial class RepositoryPatterns
{
    // Matches "*", "<namespace>/*", or valid Docker repository names ("team-a/app", "library/nginx", "my-app").
    [GeneratedRegex(@"^(\*|[a-z0-9]+([._-][a-z0-9]+)*(\/[a-z0-9]+([._-][a-z0-9]+)*)*(\/\*)?)$", RegexOptions.Compiled)]
    private static partial Regex RepositoryPatternRegex();

    // OCI Distribution Spec repository name: lowercase alphanumeric segments separated by "/", max 255 chars.
    [GeneratedRegex(@"^[a-z0-9]+(?:(?:[._]|__|[-]+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|[-]+)[a-z0-9]+)*)*$", RegexOptions.Compiled)]
    private static partial Regex RepositoryNameRegex();

    // Matches prefix username wildcards such as "rpi-*", "lp_*", or "site01.*".
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,62}\*$", RegexOptions.Compiled)]
    private static partial Regex UsernamePatternRegex();

    public static bool IsValidPattern(string pattern)
        => !string.IsNullOrWhiteSpace(pattern) && RepositoryPatternRegex().IsMatch(pattern);

    public static bool IsValidRepositoryName(string? repositoryName)
        => !string.IsNullOrWhiteSpace(repositoryName)
           && repositoryName.Length <= 255
           && RepositoryNameRegex().IsMatch(repositoryName);

    public static bool IsValidUsernamePattern(string? usernamePattern)
        => !string.IsNullOrWhiteSpace(usernamePattern)
           && UsernamePatternRegex().IsMatch(usernamePattern);

    public static bool MatchesUsernamePattern(string pattern, string username)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        if (pattern.EndsWith('*'))
        {
            var prefix = pattern[..^1];
            return prefix.Length > 0 && username.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(pattern, username, StringComparison.OrdinalIgnoreCase);
    }

    public static List<string> SplitPatterns(string? rawPatterns)
    {
        if (string.IsNullOrWhiteSpace(rawPatterns))
        {
            return [];
        }

        return rawPatterns
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool TryNormalizeRepositoryPatterns(
        string? singleOrDelimited,
        List<string>? patternList,
        out List<string> normalizedPatterns,
        out string canonicalPattern)
    {
        normalizedPatterns = [];
        canonicalPattern = string.Empty;

        var rawItems = new List<string>();

        if (!string.IsNullOrWhiteSpace(singleOrDelimited))
        {
            rawItems.AddRange(singleOrDelimited.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (patternList is not null)
        {
            foreach (var item in patternList)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    rawItems.AddRange(item.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }
        }

        if (rawItems.Count == 0)
        {
            return false;
        }

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawItems)
        {
            var normalized = raw.Trim().ToLowerInvariant();
            if (!IsValidPattern(normalized))
            {
                return false;
            }

            distinct.Add(normalized);
        }

        normalizedPatterns = distinct.OrderBy(p => p, StringComparer.Ordinal).ToList();
        canonicalPattern = string.Join(",", normalizedPatterns);
        return true;
    }

    public static bool PatternMatchesRepository(string policyPatterns, string repositoryName)
    {
        foreach (var pattern in SplitPatterns(policyPatterns))
        {
            if (SinglePatternMatchesRepository(pattern, repositoryName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SinglePatternMatchesRepository(string pattern, string repositoryName)
    {
        if (!IsValidPattern(pattern) || (!IsValidRepositoryName(repositoryName) && !IsValidPattern(repositoryName)))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith("/*", StringComparison.Ordinal))
        {
            var prefix = pattern[..^1]; // Keep trailing '/' (e.g. "team-a/")
            return repositoryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(pattern, repositoryName, StringComparison.OrdinalIgnoreCase);
    }
}

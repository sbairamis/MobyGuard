using System.IO.Enumeration;
using MobyGuard.Database.Models;

namespace MobyGuard.Helpers;

/// <summary>
/// The rules a retention policy applies to the images of one repository: which tags are protected, how images
/// are ranked and when one expires. Pure: no registry or database access, so each rule can be tested on its own.
/// </summary>
public static class RetentionRules
{
    /// <summary>
    /// Creation dates before this are placeholders (the Unix epoch, or 1980 for zip-compatible tooling such as
    /// Buildpacks) rather than real build times; container images did not exist then.
    /// </summary>
    internal static readonly DateTime PlaceholderCreationDateCutoff = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static bool HasRealCreationDate(DateTime? createdAt)
        => createdAt.HasValue && createdAt.Value >= PlaceholderCreationDateCutoff;

    /// <summary>
    /// Decides whether the image at <paramref name="newestFirstIndex"/> (0 = newest non-protected image) expires.
    /// Each configured rule must agree before an image is deleted: Keep Last N is a floor that Max Age can never
    /// cut into, and Max Age spares recent images beyond the newest N.
    /// </summary>
    internal static (bool Expired, string Reason) EvaluateExpiry(
        RetentionPolicy policy,
        int newestFirstIndex,
        DateTime? createdAt,
        DateTime nowUtc)
    {
        var keepLast = policy.KeepLastCount;
        var maxAgeDays = policy.MaxAgeDays;

        if (keepLast.HasValue && newestFirstIndex < keepLast.Value)
        {
            return (false, $"Among the newest {keepLast.Value} image(s)");
        }

        if (maxAgeDays.HasValue)
        {
            if (!createdAt.HasValue)
            {
                return (false, "Creation date unknown, so it cannot be judged by age");
            }

            if ((nowUtc - createdAt.Value).TotalDays <= maxAgeDays.Value)
            {
                return (false, $"Not older than {maxAgeDays.Value} day(s)");
            }

            return (true, keepLast.HasValue
                ? $"Beyond the newest {keepLast.Value} image(s) and older than {maxAgeDays.Value} day(s)"
                : $"Older than {maxAgeDays.Value} day(s)");
        }

        return (true, $"Beyond the newest {keepLast!.Value} image(s)");
    }

    internal static List<string> ParseProtectedPatterns(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        // Accept commas, semicolons and any whitespace: "latest prod*" must mean two patterns, not one that
        // matches nothing.
        return raw
            .Split(ProtectedTagPatternSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static readonly char[] ProtectedTagPatternSeparators = [',', ';', ' ', '\t', '\r', '\n'];

    internal static string? FindMatchingProtectedPattern(string tag, List<string> patterns)
    {
        foreach (var pattern in patterns)
        {
            if (FileSystemName.MatchesSimpleExpression(pattern, tag, ignoreCase: true))
            {
                return pattern;
            }
        }

        return null;
    }

    /// <summary>
    /// Groups tags into images by digest, since deleting is per image: the registry removes every tag that points
    /// at it. Each tag carries the protected pattern it matches, if any.
    /// </summary>
    internal static List<RetentionImage> GroupIntoImages(
        IEnumerable<(string Tag, string Digest, DateTime? CreatedAt)> tags,
        List<string> protectedPatterns)
        => tags
            .Select(t => (t.Tag, t.Digest, t.CreatedAt, MatchedProtectedPattern: FindMatchingProtectedPattern(t.Tag, protectedPatterns)))
            .GroupBy(s => s.Digest, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RetentionImage(
                g.Key,
                g.First().CreatedAt,
                g.OrderBy(s => s.Tag, StringComparer.Ordinal).Select(s => (s.Tag, s.MatchedProtectedPattern)).ToList()))
            .ToList();

    /// <summary>
    /// Judges every image of a repository, in the order the outcome is reported: protected images first, then
    /// images of unknown age, then the rest newest first. Kept tags get one verdict each; an expired image gets one
    /// verdict, because it is deleted as a whole.
    /// </summary>
    internal static List<RetentionVerdict> Decide(RetentionPolicy policy, List<RetentionImage> images, DateTime nowUtc)
    {
        var verdicts = new List<RetentionVerdict>();

        // 1. Images carrying a protected tag are kept, together with their other tags.
        foreach (var image in images.Where(i => i.ProtectingTag is not null))
        {
            foreach (var (tag, pattern) in image.Tags)
            {
                verdicts.Add(pattern is not null
                    ? new RetentionVerdict(image, RetentionOutcome.Protected, $"Protected by pattern '{pattern}'", tag)
                    : new RetentionVerdict(image, RetentionOutcome.SharedWithProtected, $"Same image as protected tag '{image.ProtectingTag}'", tag));
            }
        }

        // 2. Images whose age is unknown are kept. Without a real creation date there is no basis for ranking
        //    or ageing them, and reproducible builds (Jib, ko, Bazel, Nix, Buildpacks) stamp every image
        //    with 1970/1980, which would otherwise make the newest release look decades old.
        foreach (var image in images.Where(i => i.ProtectingTag is null && !HasRealCreationDate(i.CreatedAt)))
        {
            var reason = image.CreatedAt is null
                ? "Image has no creation date; never deleted automatically"
                : $"Placeholder creation date {image.CreatedAt.Value:yyyy-MM-dd} (reproducible build); never deleted automatically";
            foreach (var (tag, _) in image.Tags)
            {
                verdicts.Add(new RetentionVerdict(image, RetentionOutcome.Kept, reason, tag));
            }
        }

        // 3. Rank the remaining images newest-first and apply the policy rules to each image.
        var ranked = images
            .Where(i => i.ProtectingTag is null && HasRealCreationDate(i.CreatedAt))
            .OrderByDescending(i => i.CreatedAt!.Value)
            .ThenByDescending(i => i.Tags[^1].Tag, StringComparer.Ordinal)
            .ToList();

        for (var index = 0; index < ranked.Count; index++)
        {
            var image = ranked[index];
            var (expired, reason) = EvaluateExpiry(policy, index, image.CreatedAt, nowUtc);

            if (expired)
            {
                verdicts.Add(new RetentionVerdict(image, RetentionOutcome.Expired, reason));
                continue;
            }

            foreach (var (tag, _) in image.Tags)
            {
                verdicts.Add(new RetentionVerdict(image, RetentionOutcome.Kept, reason, tag));
            }
        }

        return verdicts;
    }
}

internal sealed record RetentionImage(
    string Digest,
    DateTime? CreatedAt,
    List<(string Tag, string? MatchedProtectedPattern)> Tags)
{
    public string? ProtectingTag => Tags.FirstOrDefault(t => t.MatchedProtectedPattern is not null).Tag;
}

internal enum RetentionOutcome
{
    /// <summary>The tag matches a protected pattern.</summary>
    Protected,

    /// <summary>The tag points at the same image as a protected tag.</summary>
    SharedWithProtected,

    /// <summary>The policy keeps the image.</summary>
    Kept,

    /// <summary>The policy deletes the image with all its tags.</summary>
    Expired
}

/// <summary>The outcome for one tag, or for a whole image when it expired (<see cref="Tag"/> is then null).</summary>
internal sealed record RetentionVerdict(RetentionImage Image, RetentionOutcome Outcome, string Reason, string? Tag = null);

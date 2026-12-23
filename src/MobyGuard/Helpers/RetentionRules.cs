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
    /// Decides whether an image expires. <paramref name="newestFirstIndex"/> is its place among the images Keep Last
    /// counts (0 = the newest), or null when Keep Last does not count it; <paramref name="notCounted"/> then says why.
    /// Each configured rule must agree before an image is deleted: Keep Last N is a floor that Max Age can never cut
    /// into, and Max Age spares recent images beyond the newest N, counted or not.
    /// </summary>
    internal static (bool Expired, string Reason) EvaluateExpiry(
        RetentionPolicy policy,
        int? newestFirstIndex,
        DateTime? createdAt,
        DateTime nowUtc,
        string? notCounted = null)
    {
        var keepLast = policy.KeepLastCount;
        var maxAgeDays = policy.MaxAgeDays;
        var images = TagCounting.Of(policy).IsFiltered ? "counted image(s)" : "image(s)";

        if (keepLast.HasValue && newestFirstIndex < keepLast.Value)
        {
            return (false, $"Among the newest {keepLast.Value} {images}");
        }

        var notKeptByCount = notCounted ?? (keepLast.HasValue ? $"Beyond the newest {keepLast.Value} {images}" : null);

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

            return (true, notKeptByCount is not null
                ? $"{notKeptByCount} and older than {maxAgeDays.Value} day(s)"
                : $"Older than {maxAgeDays.Value} day(s)");
        }

        return (true, notKeptByCount ?? "No rule keeps it");
    }

    /// <summary>Splits protected, counted or uncounted tag patterns as they are typed or stored.</summary>
    internal static List<string> ParseTagPatterns(string? raw)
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

    internal static string? FindMatchingPattern(string tag, List<string> patterns)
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
    /// at it. Each tag carries the protected pattern it matches, if any. References are the digests of the images a
    /// multi-platform image consists of.
    /// </summary>
    internal static List<RetentionImage> GroupIntoImages(
        IEnumerable<(string Tag, string Digest, DateTime? CreatedAt, IReadOnlyCollection<string> References)> tags,
        List<string> protectedPatterns)
        => tags
            .Select(t => (t.Tag, t.Digest, t.CreatedAt, t.References, MatchedProtectedPattern: FindMatchingPattern(t.Tag, protectedPatterns)))
            .GroupBy(s => s.Digest, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RetentionImage(
                g.Key,
                g.First().CreatedAt,
                g.OrderBy(s => s.Tag, StringComparer.Ordinal).Select(s => (s.Tag, s.MatchedProtectedPattern)).ToList(),
                g.First().References))
            .ToList();

    /// <summary>
    /// Judges every image of a repository, in the order the outcome is reported: protected images first, then
    /// images of unknown age, then the rest newest first. Kept tags get one verdict each; an expired image gets one
    /// verdict, because it is deleted as a whole. An image that a kept multi-platform image consists of is kept too:
    /// deleting it would leave that image's tag in place but break pulls of the platform.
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

        // 3. Rank the remaining images newest-first and apply the policy rules to each image. Keep Last gives its
        //    places to the images it counts, in that order; the others are left to Max Age.
        var ranked = images
            .Where(i => i.ProtectingTag is null && HasRealCreationDate(i.CreatedAt))
            .OrderByDescending(i => i.CreatedAt!.Value)
            .ThenByDescending(i => i.Tags[^1].Tag, StringComparer.Ordinal)
            .ToList();

        var counting = TagCounting.Of(policy);
        var judged = new List<(RetentionImage Image, (bool Expired, string Reason) Expiry)>(ranked.Count);
        var place = 0;
        foreach (var image in ranked)
        {
            var notCounted = policy.KeepLastCount is { } keepLast ? counting.WhyNotCounted(image, keepLast) : null;
            judged.Add((image, notCounted is null
                ? EvaluateExpiry(policy, place++, image.CreatedAt, nowUtc)
                : EvaluateExpiry(policy, null, image.CreatedAt, nowUtc, notCounted)));
        }

        // References already include nested images, so one pass over the kept images finds everything they need.
        var tagOfKeptImageUsing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kept in images.Except(judged.Where(j => j.Expiry.Expired).Select(j => j.Image)))
        {
            foreach (var digest in kept.References)
            {
                tagOfKeptImageUsing.TryAdd(digest, kept.Tags[0].Tag);
            }
        }

        foreach (var (image, (expired, reason)) in judged)
        {
            if (expired && tagOfKeptImageUsing.TryGetValue(image.Digest, out var usedBy))
            {
                foreach (var (tag, _) in image.Tags)
                {
                    verdicts.Add(new RetentionVerdict(image, RetentionOutcome.PartOfKeptImage, $"Part of multi-platform tag '{usedBy}', which is kept", tag));
                }

                continue;
            }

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
    List<(string Tag, string? MatchedProtectedPattern)> Tags,
    IReadOnlyCollection<string> References)
{
    public string? ProtectingTag => Tags.FirstOrDefault(t => t.MatchedProtectedPattern is not null).Tag;
}

/// <summary>
/// Which tags a policy's Keep Last counts: those matching a counted pattern (every tag, when there is none) and no
/// uncounted pattern. An image counts when one of its tags does, so a release tagged on a release candidate's
/// image still counts as a release.
/// </summary>
internal sealed record TagCounting(List<string> Counted, List<string> Uncounted)
{
    public static TagCounting Of(RetentionPolicy policy) => new(
        RetentionRules.ParseTagPatterns(policy.CountedTagPatterns),
        RetentionRules.ParseTagPatterns(policy.UncountedTagPatterns));

    public bool IsFiltered => Counted.Count > 0 || Uncounted.Count > 0;

    public bool Counts(string tag)
        => (Counted.Count == 0 || RetentionRules.FindMatchingPattern(tag, Counted) is not null)
           && RetentionRules.FindMatchingPattern(tag, Uncounted) is null;

    /// <summary>Why Keep Last does not count <paramref name="image"/>, or null when it does.</summary>
    public string? WhyNotCounted(RetentionImage image, int keepLast)
    {
        if (!IsFiltered || image.Tags.Any(t => Counts(t.Tag)))
        {
            return null;
        }

        var uncounted = image.Tags.Select(t => RetentionRules.FindMatchingPattern(t.Tag, Uncounted)).FirstOrDefault(p => p is not null);
        return uncounted is not null
            ? $"Not counted toward the newest {keepLast} (tag matches '{uncounted}')"
            : $"Not counted toward the newest {keepLast} (no tag matches {string.Join(" or ", Counted.Select(p => $"'{p}'"))})";
    }
}

internal enum RetentionOutcome
{
    /// <summary>The tag matches a protected pattern.</summary>
    Protected,

    /// <summary>The tag points at the same image as a protected tag.</summary>
    SharedWithProtected,

    /// <summary>The rules would delete the image, but a multi-platform image that is kept consists of it.</summary>
    PartOfKeptImage,

    /// <summary>The policy keeps the image.</summary>
    Kept,

    /// <summary>The policy deletes the image with all its tags.</summary>
    Expired
}

/// <summary>The outcome for one tag, or for a whole image when it expired (<see cref="Tag"/> is then null).</summary>
internal sealed record RetentionVerdict(RetentionImage Image, RetentionOutcome Outcome, string Reason, string? Tag = null);

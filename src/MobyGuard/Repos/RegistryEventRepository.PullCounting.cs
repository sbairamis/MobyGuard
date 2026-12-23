using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace MobyGuard.Repos;

public partial class RegistryEventRepository
{
    /// <summary>
    /// How long one client's manifest requests for a repository are treated as one pull. A pull fetches the image
    /// index and then a platform image (two GETs), or resolves a tag with HEAD and then fetches by digest; all of it
    /// happens within a second or two.
    /// </summary>
    internal static readonly TimeSpan PullSessionWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Turns registry pull events into pull counts, following Docker Hub's definition: a pull is a GET of an image's
    /// manifest. So a check that finds the local image up to date (a HEAD only, which is all `docker pull` sends then
    /// with the containerd image store, and what update checkers send) is not a pull.
    /// <list type="bullet">
    /// <item>GET by tag: one pull of that tag.</item>
    /// <item>HEAD by tag: not counted; remembers the digest the tag resolved to, so the GET by digest that follows
    /// (containerd, Kubernetes, Docker 29) is counted once for the tag.</item>
    /// <item>GET by digest that a HEAD by tag just resolved to: one pull of that tag.</item>
    /// <item>Any other GET by digest: a pull of that digest, unless the same client's pull of this repository is under
    /// way, in which case it is the platform image of an index already counted.</item>
    /// </list>
    /// A client is the actor, IP address and user agent. Clients sharing all three (machines behind one NAT, same
    /// account and tool) that pull the same repository within <see cref="PullSessionWindow"/> count once.
    /// <para>A tag counts the pulls of the image it points to now. When a push moves it to another image, its count
    /// starts again, and the earlier pulls stay only in the repository's total. Changes are stored in the order the
    /// registry reported them, so pulls of the old image just before a push are not counted for the new one.</para>
    /// </summary>
    private sealed class PullCountBatch(IMemoryCache cache)
    {
        private readonly Dictionary<string, string> _pendingCacheEntries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingRemovals = new(StringComparer.Ordinal);
        private readonly List<PullCountChange> _changes = [];
        private readonly Dictionary<(string Repository, string Reference), PullCountChange> _lastChanges = new();

        public bool HasCounts => _changes.Count > 0;

        public IReadOnlyList<PullCountChange> Changes => _changes;

        /// <summary>A push of a tag: from now on the tag's pulls count for <paramref name="digest"/>.</summary>
        public void ObservePush(string repository, string tag, string digest)
        {
            if (tag.Length == 0 || digest.Length == 0)
            {
                return;
            }

            var change = new PullCountChange(repository, tag, digest, IsTagMove: true);
            _changes.Add(change);
            _lastChanges[(repository, tag)] = change;
        }

        public void Observe(string repository, string tag, string digest, string? method, string client, DateTime pulledAtUtc)
        {
            var sessionKey = $"registry:pull-session:{repository}|{client}";
            var hintKey = $"registry:pull-tag-hint:{repository}|{client}|{digest}";
            var isHead = string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

            if (isHead)
            {
                if (tag.Length > 0 && digest.Length > 0)
                {
                    _pendingCacheEntries[hintKey] = tag;
                    _pendingRemovals.Remove(hintKey);
                }

                return;
            }

            string reference;
            if (tag.Length > 0)
            {
                reference = tag;
            }
            else if (digest.Length == 0)
            {
                return;
            }
            else if (Lookup(hintKey) is { } resolvedTag)
            {
                // The fetch that follows a HEAD by tag. Used once, so a repeated fetch is not a second pull.
                reference = resolvedTag;
                _pendingCacheEntries.Remove(hintKey);
                _pendingRemovals.Add(hintKey);
            }
            else if (Lookup(sessionKey) is not null)
            {
                return;
            }
            else
            {
                reference = digest;
            }

            _pendingCacheEntries[sessionKey] = reference;

            if (!_lastChanges.TryGetValue((repository, reference), out var last) || last.IsTagMove || last.Digest != digest)
            {
                last = new PullCountChange(repository, reference, digest, IsTagMove: false);
                _changes.Add(last);
                _lastChanges[(repository, reference)] = last;
            }

            last.Count++;
            if (pulledAtUtc > last.LastPulledAt)
            {
                last.LastPulledAt = pulledAtUtc;
            }
        }

        private string? Lookup(string key)
            => _pendingCacheEntries.TryGetValue(key, out var pending)
                ? pending
                : _pendingRemovals.Contains(key) ? null : cache.Get<string>(key);

        /// <summary>Remembers this batch's sessions and tag hints, once its counts are stored.</summary>
        public void Commit()
        {
            foreach (var key in _pendingRemovals)
            {
                cache.Remove(key);
            }

            foreach (var (key, value) in _pendingCacheEntries)
            {
                cache.Set(key, value, PullSessionWindow);
            }
        }
    }

    /// <summary>Pulls of one image by one reference, or a push that moved a tag to <see cref="Digest"/>.</summary>
    private sealed record PullCountChange(string Repository, string Reference, string Digest, bool IsTagMove)
    {
        public long Count { get; set; }
        public DateTime LastPulledAt { get; set; }
    }

    /// <summary>
    /// Stores the batch's changes in order, one statement each, so concurrent batches cannot lose an increment. A
    /// count for another image than the stored one moves the stored count to the earlier images' total first. A
    /// count without a digest (made before images were told apart) belongs to whichever image is counted next.
    /// </summary>
    private async Task SavePullCountsAsync(PullCountBatch batch)
    {
        foreach (var change in batch.Changes)
        {
            if (change.IsTagMove)
            {
                await context.Database.ExecuteSqlAsync($"""
                    UPDATE "ImagePullCounts" SET
                        "EarlierImagesPullCount" = "EarlierImagesPullCount" + "PullCount",
                        "PullCount" = 0,
                        "Digest" = {change.Digest}
                    WHERE "Repository" = {change.Repository} AND "Reference" = {change.Reference}
                        AND "Digest" <> {change.Digest}
                    """);
                continue;
            }

            // In SQLite, every expression of an upsert's SET reads the row as it was before the update.
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO "ImagePullCounts" ("Repository", "Reference", "Digest", "PullCount", "EarlierImagesPullCount", "LastPulledAt")
                VALUES ({change.Repository}, {change.Reference}, {change.Digest}, {change.Count}, 0, {change.LastPulledAt})
                ON CONFLICT ("Repository", "Reference") DO UPDATE SET
                    "EarlierImagesPullCount" = "EarlierImagesPullCount"
                        + CASE WHEN excluded."Digest" <> '' AND "Digest" NOT IN ('', excluded."Digest") THEN "PullCount" ELSE 0 END,
                    "PullCount" = CASE WHEN excluded."Digest" <> '' AND "Digest" NOT IN ('', excluded."Digest")
                        THEN excluded."PullCount" ELSE "PullCount" + excluded."PullCount" END,
                    "Digest" = CASE WHEN excluded."Digest" <> '' THEN excluded."Digest" ELSE "Digest" END,
                    "LastPulledAt" = MAX("LastPulledAt", excluded."LastPulledAt")
                """);
        }
    }
}

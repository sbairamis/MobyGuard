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
    /// </summary>
    private sealed class PullCountBatch(IMemoryCache cache)
    {
        private readonly Dictionary<string, string> _pendingCacheEntries = new(StringComparer.Ordinal);
        private readonly HashSet<string> _pendingRemovals = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Repository, string Reference), (long Count, DateTime LastPulledAt)> _counts = new();

        public bool HasCounts => _counts.Count > 0;

        public IEnumerable<KeyValuePair<(string Repository, string Reference), (long Count, DateTime LastPulledAt)>> Counts => _counts;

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
            _counts[(repository, reference)] = _counts.TryGetValue((repository, reference), out var current)
                ? (current.Count + 1, pulledAtUtc > current.LastPulledAt ? pulledAtUtc : current.LastPulledAt)
                : (1, pulledAtUtc);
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

    /// <summary>Adds the batch's pulls in one statement per image, so concurrent batches cannot lose an increment.</summary>
    private async Task SavePullCountsAsync(PullCountBatch batch)
    {
        foreach (var ((repository, reference), (count, lastPulledAt)) in batch.Counts)
        {
            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO "ImagePullCounts" ("Repository", "Reference", "PullCount", "LastPulledAt")
                VALUES ({repository}, {reference}, {count}, {lastPulledAt})
                ON CONFLICT ("Repository", "Reference") DO UPDATE SET
                    "PullCount" = "PullCount" + excluded."PullCount",
                    "LastPulledAt" = MAX("LastPulledAt", excluded."LastPulledAt")
                """);
        }
    }
}

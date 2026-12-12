using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text.Json;
using MobyGuard.Database.Dtos.TokenDtos;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public partial class RegistryRepository
{
    /// <summary>Concurrent registry requests per repository scan: enough to hide latency without flooding the registry.</summary>
    internal const int RetentionScanParallelism = 8;

    internal sealed record RetentionTag(string Tag, string Digest, DateTime? CreatedAt);

    internal sealed class RetentionRepositoryScan
    {
        /// <summary>Set when the tag list itself could not be read completely.</summary>
        public string? ListingProblem { get; set; }

        public List<RetentionTag> Tags { get; } = [];

        public List<(string Tag, string Problem)> UnreadableTags { get; } = [];
    }

    private sealed record ImageDate(DateTime? CreatedAt, string? Problem);

    /// <summary>
    /// Reads the digest and creation date of every tag in a repository for retention. Unlike GetTags/GetManifest
    /// this mints one registry token per repository, does no per-call permission lookups (callers are admins or
    /// the scheduler), fetches each image's platform manifest and config once however many tags point at it, and
    /// runs up to <see cref="RetentionScanParallelism"/> requests at a time.
    /// Registry errors are reported per tag rather than swallowed, so retention can fail closed.
    /// </summary>
    internal async Task<RetentionRepositoryScan> ScanRepositoryForRetentionAsync(
        string repoName,
        CancellationToken cancellationToken = default)
    {
        var scan = new RetentionRepositoryScan();

        using var client = CreateRegistryClient([
            new RegistryAccessEntryDto
            {
                Type = "repository",
                Name = repoName,
                Actions = ["pull"]
            }
        ]);

        List<string>? tags;
        bool truncated;
        try
        {
            (tags, truncated) = await RegistryProtocol.FetchAllTagsAsync(client, repoName);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Unable to list tags of {Repository} for retention", LogSanitizer.Clean(repoName));
            scan.ListingProblem = "Could not list tags (registry unreachable)";
            return scan;
        }

        if (tags is null)
        {
            scan.ListingProblem = "Could not list tags (registry error)";
            return scan;
        }

        if (truncated)
        {
            scan.ListingProblem = "Tag list is longer than the paging limit, so it could not be read completely";
            return scan;
        }

        var imageDates = new ConcurrentDictionary<string, Lazy<Task<ImageDate>>>(StringComparer.OrdinalIgnoreCase);
        using var throttle = new SemaphoreSlim(RetentionScanParallelism);

        var results = await Task.WhenAll(tags.Select(async tag =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                return await ResolveRetentionTagAsync(client, repoName, tag, imageDates, cancellationToken);
            }
            finally
            {
                throttle.Release();
            }
        }));

        foreach (var (tag, resolved, problem) in results)
        {
            if (resolved is not null)
            {
                scan.Tags.Add(resolved);
            }
            else
            {
                scan.UnreadableTags.Add((tag, problem ?? "Could not read manifest"));
            }
        }

        return scan;
    }

    private async Task<(string Tag, RetentionTag? Resolved, string? Problem)> ResolveRetentionTagAsync(
        HttpClient client,
        string repoName,
        string tag,
        ConcurrentDictionary<string, Lazy<Task<ImageDate>>> imageDates,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{repoName}/manifests/{Uri.EscapeDataString(tag)}");
            AddManifestAcceptHeaders(request);

            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return (tag, null, $"Could not read manifest (HTTP {(int)response.StatusCode})");
            }

            var digest = response.Headers.TryGetValues("Docker-Content-Digest", out var digestValues)
                ? digestValues.FirstOrDefault()
                : null;
            if (!RegistryProtocol.IsValidDigest(digest))
            {
                return (tag, null, "Registry did not return the manifest digest");
            }

            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);

            // Tags of the same image share one lookup of its platform manifest and config.
            var imageDate = await imageDates
                .GetOrAdd(digest!, _ => new Lazy<Task<ImageDate>>(() => ResolveImageDateAsync(client, repoName, body, cancellationToken)))
                .Value;

            return imageDate.Problem is null
                ? (tag, new RetentionTag(tag, digest!, imageDate.CreatedAt), null)
                : (tag, null, imageDate.Problem);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Unable to read {Repository}:{Tag} for retention", LogSanitizer.Clean(repoName), LogSanitizer.Clean(tag));
            return (tag, null, "Could not read manifest (registry unreachable)");
        }
    }

    /// <summary>
    /// Finds an image's creation date from its config (for an index, from its linux/amd64 or first real platform).
    /// An HTTP failure is a Problem; content that has no parsable date is a legitimate "no date".
    /// </summary>
    private async Task<ImageDate> ResolveImageDateAsync(
        HttpClient client,
        string repoName,
        byte[] manifestBody,
        CancellationToken cancellationToken)
    {
        try
        {
            string? configDigest;
            using (var manifestDoc = ParseJsonOrNull(manifestBody))
            {
                if (manifestDoc is null)
                {
                    return new ImageDate(null, null);
                }

                var root = manifestDoc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("manifests", out var manifests)
                    && manifests.ValueKind == JsonValueKind.Array)
                {
                    var platform = RegistryProtocol.SelectDefaultPlatform(RegistryProtocol.ParsePlatforms(manifests));
                    if (platform is null || string.IsNullOrWhiteSpace(platform.Digest))
                    {
                        return new ImageDate(null, null);
                    }

                    using var platformRequest = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"/v2/{repoName}/manifests/{Uri.EscapeDataString(platform.Digest)}");
                    AddManifestAcceptHeaders(platformRequest);

                    using var platformResponse = await client.SendAsync(platformRequest, cancellationToken);
                    if (!platformResponse.IsSuccessStatusCode)
                    {
                        return new ImageDate(null, $"Could not read platform manifest (HTTP {(int)platformResponse.StatusCode}), so its creation date is unknown");
                    }

                    using var platformDoc = ParseJsonOrNull(await platformResponse.Content.ReadAsByteArrayAsync(cancellationToken));
                    configDigest = platformDoc is null ? null : ConfigDigestOf(platformDoc.RootElement);
                }
                else
                {
                    configDigest = ConfigDigestOf(root);
                }
            }

            if (configDigest is null)
            {
                return new ImageDate(null, null);
            }

            using var configResponse = await client.GetAsync($"/v2/{repoName}/blobs/{Uri.EscapeDataString(configDigest)}", cancellationToken);
            if (!configResponse.IsSuccessStatusCode)
            {
                return new ImageDate(null, $"Could not read image config (HTTP {(int)configResponse.StatusCode}), so its creation date is unknown");
            }

            using var configDoc = ParseJsonOrNull(await configResponse.Content.ReadAsByteArrayAsync(cancellationToken));
            return new ImageDate(
                configDoc is not null && RegistryProtocol.TryParseCreated(configDoc.RootElement, out var createdAt) ? createdAt : null,
                null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Unable to read an image config in {Repository} for retention", LogSanitizer.Clean(repoName));
            return new ImageDate(null, "Could not read image config (registry unreachable), so its creation date is unknown");
        }
    }

    private static string? ConfigDigestOf(JsonElement manifestRoot)
        => manifestRoot.ValueKind == JsonValueKind.Object
           && manifestRoot.TryGetProperty("config", out var config)
           && config.ValueKind == JsonValueKind.Object
           && config.TryGetProperty("digest", out var digestProp)
           && digestProp.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(digestProp.GetString())
            ? digestProp.GetString()
            : null;

    private static JsonDocument? ParseJsonOrNull(byte[] content)
    {
        try
        {
            return JsonDocument.Parse(content);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void AddManifestAcceptHeaders(HttpRequestMessage request)
    {
        foreach (var accept in RegistryProtocol.ManifestAcceptHeaders)
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        }
    }
}

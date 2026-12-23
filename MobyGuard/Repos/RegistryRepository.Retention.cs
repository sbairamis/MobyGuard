using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.TokenDtos;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public partial class RegistryRepository
{
    /// <summary>Concurrent registry requests per repository scan: enough to hide latency without flooding the registry.</summary>
    internal const int RetentionScanParallelism = 8;

    /// <summary>
    /// How many image indexes nested inside one tag's index are read to find the images they consist of. Real
    /// images rarely nest at all; the limit keeps a crafted one from causing endless requests.
    /// </summary>
    internal const int MaxNestedIndexes = 20;

    /// <summary>A tag as retention sees it. <paramref name="References"/> holds the digests of the images a
    /// multi-platform tag consists of, however deeply nested; it is empty for a single image.</summary>
    internal sealed record RetentionTag(string Tag, string Digest, DateTime? CreatedAt, IReadOnlyCollection<string> References);

    internal sealed class RetentionRepositoryScan
    {
        /// <summary>Set when the tag list itself could not be read completely.</summary>
        public string? ListingProblem { get; set; }

        public List<RetentionTag> Tags { get; } = [];

        public List<(string Tag, string Problem)> UnreadableTags { get; } = [];
    }

    /// <summary>
    /// What one image is: its build date and the images it consists of, for retention; and for the tag list its
    /// compressed size (of the default platform, for a multi-platform image) and its platforms, such as
    /// "linux/arm64/v8", attestations left out.
    /// </summary>
    private sealed record ImageDetails(
        DateTime? CreatedAt,
        IReadOnlyCollection<string> References,
        string? Problem = null,
        long SizeBytes = 0,
        IReadOnlyList<string>? Platforms = null)
    {
        public static ImageDetails Unreadable(string problem) => new(null, [], problem);
    }

    /// <summary>The compressed size of an image manifest's layers.</summary>
    private static long LayersSize(JsonElement manifestRoot)
    {
        if (manifestRoot.ValueKind != JsonValueKind.Object
            || !manifestRoot.TryGetProperty("layers", out var layers)
            || layers.ValueKind != JsonValueKind.Array)
        {
            return 0;
        }

        long size = 0;
        foreach (var layer in layers.EnumerateArray())
        {
            if (layer.ValueKind == JsonValueKind.Object
                && layer.TryGetProperty("size", out var layerSize)
                && layerSize.TryGetInt64(out var bytes)
                && bytes > 0)
            {
                size += bytes;
            }
        }

        return size;
    }

    /// <summary>A single-platform image's platform, from its config, or null when the config names none.</summary>
    private static string? ConfigPlatform(JsonElement config)
    {
        string Part(string name) => config.ValueKind == JsonValueKind.Object
                                    && config.TryGetProperty(name, out var value)
                                    && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

        var platform = new RegistryPlatformDto { Os = Part("os"), Architecture = Part("architecture"), Variant = Part("variant") };
        return platform.Os.Length > 0 && platform.Architecture.Length > 0 ? PlatformName(platform) : null;
    }

    private static string PlatformName(RegistryPlatformDto platform)
        => string.Join('/', new[] { platform.Os, platform.Architecture, platform.Variant }.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>
    /// Reads the digest, creation date and platform images of every tag in a repository for retention. Unlike GetTags/GetManifest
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

        var images = new ConcurrentDictionary<string, Lazy<Task<ImageDetails>>>(StringComparer.OrdinalIgnoreCase);
        using var throttle = new SemaphoreSlim(RetentionScanParallelism);

        var results = await Task.WhenAll(tags.Select(async tag =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                return await ResolveRetentionTagAsync(client, repoName, tag, images, cancellationToken);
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
        ConcurrentDictionary<string, Lazy<Task<ImageDetails>>> images,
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
            var image = await images
                .GetOrAdd(digest!, _ => new Lazy<Task<ImageDetails>>(() => ResolveImageDetailsAsync(client, repoName, body, cancellationToken)))
                .Value;

            return image.Problem is null
                ? (tag, new RetentionTag(tag, digest!, image.CreatedAt, image.References), null)
                : (tag, null, image.Problem);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Unable to read {Repository}:{Tag}", LogSanitizer.Clean(repoName), LogSanitizer.Clean(tag));
            return (tag, null, "Could not read manifest (registry unreachable)");
        }
    }

    /// <summary>
    /// Finds the images a multi-platform tag consists of, and the creation date from the image config (for an index,
    /// from its linux/amd64 or first real platform). An HTTP failure is a Problem, and so is a manifest that cannot
    /// be read: it may be an index whose images must be kept. A config without a parsable date is a legitimate
    /// "no date".
    /// </summary>
    private async Task<ImageDetails> ResolveImageDetailsAsync(
        HttpClient client,
        string repoName,
        byte[] manifestBody,
        CancellationToken cancellationToken)
    {
        try
        {
            string? configDigest;
            IReadOnlyCollection<string> references = [];
            long sizeBytes = 0;
            IReadOnlyList<string> platformNames = [];
            using (var manifestDoc = ParseJsonOrNull(manifestBody))
            {
                if (manifestDoc is null)
                {
                    return ImageDetails.Unreadable("Could not read manifest (invalid content)");
                }

                var root = manifestDoc.RootElement;
                if (TryGetIndexEntries(root, out var entries))
                {
                    var platforms = RegistryProtocol.ParsePlatforms(entries);
                    platformNames = platforms.Where(p => !p.IsAttestation).Select(PlatformName).ToList();
                    (references, var problem) = await CollectReferencesAsync(client, repoName, platforms, cancellationToken);
                    if (problem is not null)
                    {
                        return ImageDetails.Unreadable(problem);
                    }

                    var platform = RegistryProtocol.SelectDefaultPlatform(platforms);
                    if (platform is null || string.IsNullOrWhiteSpace(platform.Digest))
                    {
                        return new ImageDetails(null, references, Platforms: platformNames);
                    }

                    using var platformRequest = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"/v2/{repoName}/manifests/{Uri.EscapeDataString(platform.Digest)}");
                    AddManifestAcceptHeaders(platformRequest);

                    using var platformResponse = await client.SendAsync(platformRequest, cancellationToken);
                    if (!platformResponse.IsSuccessStatusCode)
                    {
                        return ImageDetails.Unreadable($"Could not read platform manifest (HTTP {(int)platformResponse.StatusCode}), so its creation date is unknown");
                    }

                    using var platformDoc = ParseJsonOrNull(await platformResponse.Content.ReadAsByteArrayAsync(cancellationToken));
                    configDigest = platformDoc is null ? null : ConfigDigestOf(platformDoc.RootElement);
                    sizeBytes = platformDoc is null ? 0 : LayersSize(platformDoc.RootElement);
                }
                else
                {
                    configDigest = ConfigDigestOf(root);
                    sizeBytes = LayersSize(root);
                }
            }

            if (configDigest is null)
            {
                return new ImageDetails(null, references, SizeBytes: sizeBytes, Platforms: platformNames);
            }

            using var configResponse = await RegistryProtocol.GetImageConfigAsync(client, repoName, configDigest, cancellationToken);
            if (!configResponse.IsSuccessStatusCode)
            {
                return ImageDetails.Unreadable($"Could not read image config (HTTP {(int)configResponse.StatusCode}), so its creation date is unknown");
            }

            using var configDoc = ParseJsonOrNull(await configResponse.Content.ReadAsByteArrayAsync(cancellationToken));
            if (platformNames.Count == 0 && configDoc is not null && ConfigPlatform(configDoc.RootElement) is { } own)
            {
                platformNames = [own];
            }

            return new ImageDetails(
                configDoc is not null && RegistryProtocol.TryParseCreated(configDoc.RootElement, out var createdAt) ? createdAt : null,
                references,
                SizeBytes: sizeBytes,
                Platforms: platformNames);
        }
        catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            logger.LogWarning(ex, "An image config in {Repository} is too large to read", LogSanitizer.Clean(repoName));
            return ImageDetails.Unreadable("Image config is too large to read, so its creation date is unknown");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            logger.LogWarning(ex, "Unable to read an image config in {Repository}", LogSanitizer.Clean(repoName));
            return ImageDetails.Unreadable("Could not read image config (registry unreachable), so its creation date is unknown");
        }
        catch (InvalidOperationException ex)
        {
            // Valid JSON whose fields have an unexpected type or hold text that is not valid Unicode. Whoever pushes
            // an image chooses its manifest, so this must not end the run for other repositories.
            logger.LogWarning(ex, "Unable to read a manifest in {Repository}", LogSanitizer.Clean(repoName));
            return ImageDetails.Unreadable("Could not read manifest (invalid content)");
        }
    }

    /// <summary>
    /// Lists every digest an index consists of, including those of indexes nested inside it. A nested index the
    /// registry no longer has refers to nothing; any other failure is a Problem, because an image it needs could
    /// otherwise look unused.
    /// </summary>
    private static async Task<(IReadOnlyCollection<string> References, string? Problem)> CollectReferencesAsync(
        HttpClient client,
        string repoName,
        List<RegistryPlatformDto> entries,
        CancellationToken cancellationToken)
    {
        var references = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nestedIndexes = new Queue<string>();
        var nestedIndexesRead = 0;

        void Add(List<RegistryPlatformDto> found)
        {
            foreach (var entry in found)
            {
                if (RegistryProtocol.IsValidDigest(entry.Digest)
                    && references.Add(entry.Digest)
                    && RegistryProtocol.IsIndexMediaType(entry.MediaType))
                {
                    nestedIndexes.Enqueue(entry.Digest);
                }
            }
        }

        Add(entries);

        while (nestedIndexes.TryDequeue(out var digest))
        {
            if (++nestedIndexesRead > MaxNestedIndexes)
            {
                return ([], $"Image contains more than {MaxNestedIndexes} nested image indexes");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{repoName}/manifests/{Uri.EscapeDataString(digest)}");
            AddManifestAcceptHeaders(request);

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                return ([], $"Could not read a nested image index (HTTP {(int)response.StatusCode})");
            }

            using var document = ParseJsonOrNull(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            if (document is null)
            {
                return ([], "Could not read a nested image index (invalid content)");
            }

            if (TryGetIndexEntries(document.RootElement, out var nestedEntries))
            {
                Add(RegistryProtocol.ParsePlatforms(nestedEntries));
            }
        }

        return (references, null);
    }

    private static bool TryGetIndexEntries(JsonElement manifestRoot, out JsonElement entries)
    {
        entries = default;
        return manifestRoot.ValueKind == JsonValueKind.Object
               && manifestRoot.TryGetProperty("manifests", out entries)
               && entries.ValueKind == JsonValueKind.Array;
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

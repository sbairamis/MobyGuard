using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using MobyGuard.Database.Dtos.RegistryDtos;

namespace MobyGuard.Helpers;

/// <summary>
/// The parts of the registry HTTP API (OCI distribution) MobyGuard needs: tag and digest validation, the manifest
/// types it accepts, tag listing with pagination, and reading platforms and creation dates from manifests and
/// image configs.
/// </summary>
public static partial class RegistryProtocol
{
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled)]
    private static partial Regex OciTagRegex();

    [GeneratedRegex(@"^[a-z0-9]+(?:[+._-][a-z0-9]+)*:[0-9a-fA-F]{32,128}$", RegexOptions.Compiled)]
    private static partial Regex OciDigestRegex();

    internal static bool IsValidDigest(string? digest)
        => !string.IsNullOrWhiteSpace(digest) && OciDigestRegex().IsMatch(digest);

    internal static bool IsValidReference(string? reference)
        => !string.IsNullOrWhiteSpace(reference)
           && (OciTagRegex().IsMatch(reference) || OciDigestRegex().IsMatch(reference));

    internal static readonly string[] ManifestAcceptHeaders =
    [
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.docker.distribution.manifest.v2+json"
    ];

    /// <summary>
    /// Lists every tag of a repository, following pagination. Tags is null when the registry fails; Truncated is
    /// true when the page limit stopped the listing early.
    /// </summary>
    internal static async Task<(List<string>? Tags, bool Truncated)> FetchAllTagsAsync(HttpClient client, string repoName)
    {
        // Tags are case-sensitive in the OCI distribution spec: "v1" and "V1" are two different tags.
        var allTags = new HashSet<string>(StringComparer.Ordinal);
        string? nextTagsUrl = $"/v2/{repoName}/tags/list?n=100";
        const int maxTagPages = 500;
        var tagPagesFetched = 0;

        while (!string.IsNullOrEmpty(nextTagsUrl) && tagPagesFetched < maxTagPages)
        {
            tagPagesFetched++;
            using var response = await client.GetAsync(nextTagsUrl);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                break;
            }

            if (!response.IsSuccessStatusCode)
            {
                return (null, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);

            var pageCount = 0;
            string? lastTagInPage = null;

            if (doc.RootElement.TryGetProperty("tags", out var tagsElement)
                && tagsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in tagsElement.EnumerateArray())
                {
                    var tag = item.GetString();
                    if (!string.IsNullOrWhiteSpace(tag))
                    {
                        allTags.Add(tag);
                        lastTagInPage = tag;
                        pageCount++;
                    }
                }
            }

            var linkNext = ExtractNextLink(response.Headers);
            if (!string.IsNullOrEmpty(linkNext))
            {
                nextTagsUrl = linkNext;
            }
            else if (pageCount >= 100 && !string.IsNullOrEmpty(lastTagInPage))
            {
                nextTagsUrl = $"/v2/{repoName}/tags/list?n=100&last={Uri.EscapeDataString(lastTagInPage)}";
            }
            else
            {
                nextTagsUrl = null;
            }
        }

        var tags = allTags
            .Order(StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t, StringComparer.Ordinal)
            .ToList();
        return (tags, !string.IsNullOrEmpty(nextTagsUrl));
    }

    /// <summary>
    /// Most that is read of one registry response. Tag lists need the room: registry:2 sends all tags of a repository
    /// at once.
    /// </summary>
    internal const int MaxResponseBytes = 32 * 1024 * 1024;

    /// <summary>
    /// Most that is read of an image config. Whoever pushes an image chooses the config's size and the registry does
    /// not limit it. Real configs are a few kilobytes; this is the limit the registry has for manifests.
    /// </summary>
    internal const int MaxImageConfigBytes = 4 * 1024 * 1024;

    /// <summary>
    /// Requests an image config and reads at most <see cref="MaxImageConfigBytes"/> of it. A larger one fails with an
    /// <see cref="HttpRequestException"/> whose error is <see cref="HttpRequestError.ConfigurationLimitExceeded"/>.
    /// </summary>
    internal static async Task<HttpResponseMessage> GetImageConfigAsync(
        HttpClient client,
        string repoName,
        string configDigest,
        CancellationToken cancellationToken = default)
    {
        // The client's own timeout ends at the headers here, so it is applied to the whole response again.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(client.Timeout);

        var response = await client.GetAsync(
            $"/v2/{repoName}/blobs/{Uri.EscapeDataString(configDigest)}",
            HttpCompletionOption.ResponseHeadersRead,
            timeout.Token);
        try
        {
            if (response.IsSuccessStatusCode)
            {
                await response.Content.LoadIntoBufferAsync(MaxImageConfigBytes, timeout.Token);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>Whether a manifest of this type lists other manifests (a multi-platform image) instead of layers.</summary>
    internal static bool IsIndexMediaType(string? mediaType)
        => string.Equals(mediaType, "application/vnd.oci.image.index.v1+json", StringComparison.OrdinalIgnoreCase)
           || string.Equals(mediaType, "application/vnd.docker.distribution.manifest.list.v2+json", StringComparison.OrdinalIgnoreCase);

    internal static List<RegistryPlatformDto> ParsePlatforms(JsonElement manifestsElement)
    {
        var platforms = new List<RegistryPlatformDto>();
        foreach (var m in manifestsElement.EnumerateArray())
        {
            var pDigest = m.TryGetProperty("digest", out var dProp) ? dProp.GetString() ?? string.Empty : string.Empty;
            var pMedia = m.TryGetProperty("mediaType", out var mProp) ? mProp.GetString() ?? string.Empty : string.Empty;
            var pSize = m.TryGetProperty("size", out var sProp) && sProp.TryGetInt64(out var sz) ? sz : 0L;
            var arch = string.Empty;
            var os = string.Empty;
            var variant = string.Empty;

            if (m.TryGetProperty("platform", out var plat) && plat.ValueKind == JsonValueKind.Object)
            {
                arch = plat.TryGetProperty("architecture", out var aProp) ? aProp.GetString() ?? string.Empty : string.Empty;
                os = plat.TryGetProperty("os", out var oProp) ? oProp.GetString() ?? string.Empty : string.Empty;
                variant = plat.TryGetProperty("variant", out var vProp) ? vProp.GetString() ?? string.Empty : string.Empty;
            }

            var isAttestation = string.Equals(arch, "unknown", StringComparison.OrdinalIgnoreCase)
                || string.Equals(os, "unknown", StringComparison.OrdinalIgnoreCase)
                || (string.IsNullOrWhiteSpace(arch) && string.IsNullOrWhiteSpace(os));

            platforms.Add(new RegistryPlatformDto
            {
                Digest = pDigest,
                MediaType = pMedia,
                Size = pSize,
                Architecture = arch,
                Os = os,
                Variant = variant,
                IsAttestation = isAttestation
            });
        }

        return platforms
            .OrderBy(p => p.IsAttestation)
            .ThenBy(p => p.Os, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Architecture, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The platform whose config describes a multi-arch image: linux/amd64, else the first real platform.</summary>
    internal static RegistryPlatformDto? SelectDefaultPlatform(List<RegistryPlatformDto> platforms)
        => platforms.FirstOrDefault(p =>
               !p.IsAttestation
               && string.Equals(p.Os, "linux", StringComparison.OrdinalIgnoreCase)
               && string.Equals(p.Architecture, "amd64", StringComparison.OrdinalIgnoreCase))
           ?? platforms.FirstOrDefault(p => !p.IsAttestation)
           ?? platforms.FirstOrDefault();

    /// <summary>Reads an image config's "created" (RFC 3339) culture-independently, treating a missing offset as UTC.</summary>
    internal static bool TryParseCreated(JsonElement configRoot, out DateTime createdAtUtc)
    {
        createdAtUtc = default;
        try
        {
            if (configRoot.ValueKind != JsonValueKind.Object
                || !configRoot.TryGetProperty("created", out var createdProp)
                || createdProp.ValueKind != JsonValueKind.String
                || !DateTimeOffset.TryParse(createdProp.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return false;
            }

            createdAtUtc = parsed.UtcDateTime;
            return true;
        }
        catch (InvalidOperationException)
        {
            // Valid JSON can hold text that is not valid Unicode, which only fails when it is read.
            return false;
        }
    }

    internal static string? ExtractNextLink(HttpResponseHeaders headers)
    {
        if (!headers.TryGetValues("Link", out var linkHeaders))
        {
            return null;
        }

        foreach (var header in linkHeaders)
        {
            var links = header.Split(',');
            foreach (var linkPart in links)
            {
                var segments = linkPart.Split(';');
                if (segments.Length < 2)
                {
                    continue;
                }

                var isNext = false;
                for (var i = 1; i < segments.Length; i++)
                {
                    var param = segments[i].Trim();
                    if (param.Equals("rel=\"next\"", StringComparison.OrdinalIgnoreCase)
                        || param.Equals("rel=next", StringComparison.OrdinalIgnoreCase))
                    {
                        isNext = true;
                        break;
                    }
                }

                if (isNext)
                {
                    var target = segments[0].Trim();
                    if (target.StartsWith('<') && target.EndsWith('>'))
                    {
                        var uriString = target[1..^1];
                        if (Uri.TryCreate(uriString, UriKind.RelativeOrAbsolute, out var parsedUri))
                        {
                            return parsedUri.IsAbsoluteUri ? parsedUri.PathAndQuery : uriString;
                        }
                        return uriString;
                    }
                }
            }
        }

        return null;
    }
}

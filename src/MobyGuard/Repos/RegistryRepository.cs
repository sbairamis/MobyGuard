using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MobyGuard.Auth;
using MobyGuard.Classes;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.TokenDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Services;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public partial class RegistryRepository(
    DatabaseContext context,
    RegistryTokenSigner tokenSigner,
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    IOptions<RegistryTokenOptions> registryOptions,
    OutboundWebhookQueue webhookQueue,
    AuditService audit,
    ILogger<RegistryRepository> logger)
{
    internal const string InternalRegistryActor = "mobyguard-ui";
    private const string CatalogCacheKey = "registry:catalog:repositories";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TagsCacheDuration = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim CatalogLock = new(1, 1);

    /// <summary>Concurrent registry requests when finding the tags of an image, as for a retention scan.</summary>
    private const int TagLookupParallelism = RetentionScanParallelism;

    private static string GetTagsCacheKey(string repoName) => $"registry:tags:{repoName.ToLowerInvariant()}";

    /// <summary>
    /// How long MobyGuard trusts what it read of which image each tag points to. A push event forgets the tag it
    /// names, and Refresh or a delete forgets them all, so this only bounds how long a tag moved without an event
    /// (registry events not set up) keeps the build date of the image it pointed to before.
    /// </summary>
    private static readonly TimeSpan TagDigestsCacheDuration = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How long build dates are kept. An image never changes, so they outlast the tag digests and a Refresh: reading a
    /// tag again then takes one request rather than up to three.
    /// </summary>
    private static readonly TimeSpan ImageDatesCacheDuration = TimeSpan.FromHours(1);

    /// <summary>Repositories with more tags than this are listed by name: reading every build date would take too long.</summary>
    internal const int MaxTagsToDate = 1000;

    private static string GetTagDigestsCacheKey(string repoName) => $"registry:tag-digests:{repoName.ToLowerInvariant()}";

    private static string GetImageDatesCacheKey(string repoName) => $"registry:tag-images:{repoName.ToLowerInvariant()}";

    /// <summary>What the tag list shows about an image: its real build date (or none), compressed size and platforms.</summary>
    private sealed record TagImage(DateTime? CreatedAt, long SizeBytes, IReadOnlyList<string> Platforms);

    /// <summary>The image each tag points to, for the tags that could be read.</summary>
    private sealed record TagReadings(Dictionary<string, DateTime> Dates, Dictionary<string, (string Digest, TagImage Image)> Images);

    /// <summary>Makes creating the two caches of build dates atomic: GetOrCreate alone lets two requests each create one.</summary>
    private static readonly Lock TagDatesCacheLock = new();

    /// <summary>Which image each tag of a repository points to, as last read.</summary>
    private sealed class TagDigests
    {
        public ConcurrentDictionary<string, string> ByTag { get; } = new(StringComparer.Ordinal);

        /// <summary>One request at a time reads the tags not known yet, so that loads at the same time read each tag once.</summary>
        public SemaphoreSlim Reading { get; } = new(1, 1);
    }

    /// <summary>Forgets the catalog and the repository's tag list, and which image each of its tags points to.</summary>
    public void InvalidateRepositoryCache(string? repositoryName = null)
    {
        cache.Remove(CatalogCacheKey);
        if (!string.IsNullOrWhiteSpace(repositoryName))
        {
            var repoName = repositoryName.Trim().Trim('/');
            cache.Remove(GetTagsCacheKey(repoName));
            cache.Remove(GetTagDigestsCacheKey(repoName));
        }
    }

    /// <summary>
    /// Forgets the catalog and the repository's tag list after a push, and which image the pushed tag points to. A
    /// push without a tag (one platform of a multi-platform image) moves no tag.
    /// </summary>
    public void InvalidateAfterPush(string repositoryName, string tag)
    {
        var repoName = repositoryName.Trim().Trim('/');
        cache.Remove(CatalogCacheKey);
        cache.Remove(GetTagsCacheKey(repoName));
        if (tag.Length > 0 && cache.Get<TagDigests>(GetTagDigestsCacheKey(repoName)) is { } digests)
        {
            digests.ByTag.TryRemove(tag, out _);
        }
    }

    private readonly RegistryTokenOptions _options = registryOptions.Value;

    public async Task<Result<List<RegistryRepositoryDto>>> GetRepositories(
        int callerId,
        string? search = null,
        bool forceRefresh = false)
    {
        try
        {
            var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
            if (user is null)
            {
                return Result<List<RegistryRepositoryDto>>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var catalog = await LoadCatalogAsync(forceRefresh);
            if (catalog.Status != RepositoryStatus.Success || catalog.Data is null)
            {
                return Result<List<RegistryRepositoryDto>>.Failure(catalog.Status, catalog.ResponseMessage);
            }

            var allRepoNames = catalog.Data;

            var searchFilter = search?.Trim();
            var repositories = new List<RegistryRepositoryDto>();
            foreach (var repoName in allRepoNames)
            {
                if (!string.IsNullOrWhiteSpace(searchFilter)
                    && !repoName.Contains(searchFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var (canPull, canPush, canDelete) = EvaluateUserRepoPermissions(repoName, isAdmin, permissions);
                if (!canPull)
                {
                    continue;
                }

                repositories.Add(new RegistryRepositoryDto
                {
                    Name = repoName,
                    CanPull = canPull,
                    CanPush = canPush,
                    CanDelete = canDelete
                });
            }

            var repositoryNames = repositories.Select(r => r.Name).ToList();
            var pullTotals = await context.ImagePullCounts
                .AsNoTracking()
                .Where(p => repositoryNames.Contains(p.Repository))
                .GroupBy(p => p.Repository)
                .Select(g => new
                {
                    Repository = g.Key,
                    PullCount = g.Sum(p => p.PullCount + p.EarlierImagesPullCount),
                    LastPulledAt = g.Max(p => p.LastPulledAt)
                })
                .ToDictionaryAsync(t => t.Repository, StringComparer.Ordinal);

            var pinned = (await context.PinnedRepositories
                    .AsNoTracking()
                    .Where(p => p.UserId == callerId)
                    .Select(p => p.Repository)
                    .ToListAsync())
                .ToHashSet(StringComparer.Ordinal);

            foreach (var repository in repositories)
            {
                repository.IsPinned = pinned.Contains(repository.Name);
                if (pullTotals.TryGetValue(repository.Name, out var totals))
                {
                    repository.PullCount = totals.PullCount;
                    repository.LastPulledAt = totals.LastPulledAt;
                }
            }

            return Result<List<RegistryRepositoryDto>>.Success(
                repositories.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList());
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Unable to reach upstream Docker Registry at {RegistryUrl}", _options.RegistryUrl);
            return Result<List<RegistryRepositoryDto>>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    /// <summary>Every repository in the registry catalog (unfiltered), cached briefly.</summary>
    private async Task<Result<IReadOnlyList<string>>> LoadCatalogAsync(bool forceRefresh)
    {
        if (forceRefresh)
        {
            cache.Remove(CatalogCacheKey);
        }

        if (!cache.TryGetValue(CatalogCacheKey, out IReadOnlyList<string>? allRepoNames) || allRepoNames is null)
        {
            await CatalogLock.WaitAsync();
            try
            {
                if (forceRefresh || !cache.TryGetValue(CatalogCacheKey, out allRepoNames) || allRepoNames is null)
                {
                    using var client = CreateRegistryClient([
                        new RegistryAccessEntryDto
                        {
                            Type = "registry",
                            Name = "catalog",
                            Actions = ["*"]
                        }
                    ]);

                    var fetchedRepos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    string? nextUrl = "/v2/_catalog?n=100";
                    const int maxPages = 1000;
                    var pagesFetched = 0;

                    while (!string.IsNullOrEmpty(nextUrl) && pagesFetched < maxPages)
                    {
                        pagesFetched++;
                        using var response = await client.GetAsync(nextUrl);

                        if (!response.IsSuccessStatusCode)
                        {
                            logger.LogWarning(
                                "Upstream Docker Registry returned {StatusCode} on {Url}",
                                response.StatusCode,
                                LogSanitizer.Clean(nextUrl));
                            return Result<IReadOnlyList<string>>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
                        }

                        await using var stream = await response.Content.ReadAsStreamAsync();
                        using var doc = await JsonDocument.ParseAsync(stream);

                        var pageCount = 0;
                        string? lastRepoInPage = null;

                        if (doc.RootElement.TryGetProperty("repositories", out var reposElement)
                            && reposElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in reposElement.EnumerateArray())
                            {
                                var repoName = item.GetString();
                                if (string.IsNullOrWhiteSpace(repoName))
                                {
                                    continue;
                                }

                                fetchedRepos.Add(repoName);
                                lastRepoInPage = repoName;
                                pageCount++;
                            }
                        }

                        var linkNext = RegistryProtocol.ExtractNextLink(response.Headers);
                        if (!string.IsNullOrEmpty(linkNext))
                        {
                            nextUrl = linkNext;
                        }
                        else if (pageCount >= 100 && !string.IsNullOrEmpty(lastRepoInPage))
                        {
                            nextUrl = $"/v2/_catalog?n=100&last={Uri.EscapeDataString(lastRepoInPage)}";
                        }
                        else
                        {
                            nextUrl = null;
                        }
                    }

                    allRepoNames = fetchedRepos.ToList();
                    cache.Set(CatalogCacheKey, allRepoNames, CatalogCacheDuration);
                }
            }
            finally
            {
                CatalogLock.Release();
            }
        }

        return Result<IReadOnlyList<string>>.Success(allRepoNames);
    }

    /// <summary>
    /// The whole catalog for retention, freshly fetched. Retention is run by admins or by the scheduler as
    /// "system", so it is not filtered by any user's permissions.
    /// </summary>
    internal async Task<Result<IReadOnlyList<string>>> GetCatalogForRetentionAsync()
    {
        try
        {
            return await LoadCatalogAsync(forceRefresh: true);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Unable to reach upstream Docker Registry at {RegistryUrl}", _options.RegistryUrl);
            return Result<IReadOnlyList<string>>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    public async Task<Result<RegistryRepositoryTagsDto>> GetTags(string repository, int callerId, bool forceRefresh = false)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            if (!RepositoryPatterns.IsValidRepositoryName(repoName))
            {
                return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
            if (user is null)
            {
                return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var (canPull, canPush, canDelete) = EvaluateUserRepoPermissions(repoName, isAdmin, permissions);
            if (!canPull)
            {
                return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.Forbidden, ResponseMessages.RegistryRepositoryAccessDenied);
            }

            var tagsCacheKey = GetTagsCacheKey(repoName);
            if (forceRefresh)
            {
                cache.Remove(tagsCacheKey);
                cache.Remove(GetTagDigestsCacheKey(repoName));
            }

            if (!cache.TryGetValue(tagsCacheKey, out List<string>? tags) || tags is null)
            {
                using var client = CreateRegistryClient([
                    new RegistryAccessEntryDto
                    {
                        Type = "repository",
                        Name = repoName,
                        Actions = ["pull"]
                    }
                ]);

                (tags, _) = await RegistryProtocol.FetchAllTagsAsync(client, repoName);
                if (tags is null)
                {
                    return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
                }

                cache.Set(tagsCacheKey, tags, TagsCacheDuration);
            }

            var readings = await GetTagDatesAsync(repoName, tags);
            var dates = readings?.Dates;
            var orderedTags = dates is null ? tags : OrderNewestFirst(tags, dates);

            var pulls = await context.ImagePullCounts
                .AsNoTracking()
                .Where(p => p.Repository == repoName)
                .ToListAsync();
            var currentTags = tags.ToHashSet(StringComparer.Ordinal);

            return Result<RegistryRepositoryTagsDto>.Success(new RegistryRepositoryTagsDto
            {
                Repository = repoName,
                Tags = orderedTags,
                SortedByDate = dates is not null,
                TagDates = dates is null
                    ? []
                    : orderedTags
                        .Where(dates.ContainsKey)
                        .Select(t => new RegistryTagDateDto { Tag = t, CreatedAt = dates[t] })
                        .ToList(),
                TagImages = readings is null
                    ? []
                    : orderedTags
                        .Where(readings.Images.ContainsKey)
                        .Select(t => new RegistryTagImageDto
                        {
                            Tag = t,
                            Digest = readings.Images[t].Digest,
                            SizeBytes = readings.Images[t].Image.SizeBytes,
                            Platforms = [.. readings.Images[t].Image.Platforms]
                        })
                        .ToList(),
                CanPush = canPush,
                CanDelete = canDelete,
                PullCount = pulls.Sum(p => p.PullCount + p.EarlierImagesPullCount),
                LastPulledAt = pulls.Count > 0 ? pulls.Max(p => p.LastPulledAt) : null,
                // A tag whose image has not been pulled since the tag moved to it is left out, rather than shown
                // with the date its earlier image was last pulled.
                TagPulls = pulls
                    .Where(p => currentTags.Contains(p.Reference) && p.PullCount > 0)
                    .Select(p => new RegistryTagPullsDto { Tag = p.Reference, PullCount = p.PullCount, LastPulledAt = p.LastPulledAt })
                    .ToList()
            });
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Unable to reach upstream Docker Registry while fetching tags for {Repository}", LogSanitizer.Clean(repository));
            return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    /// <summary>
    /// The build date of each tag that has a real one, for listing the newest first. Dates are read the way retention
    /// reads them, so the list and retention agree on which image is newest and on which have no real date. What was
    /// read before comes from the cache; a tag that cannot be read is left out and tried again next time. Null when
    /// the repository has more than <see cref="MaxTagsToDate"/> tags.
    /// </summary>
    private async Task<TagReadings?> GetTagDatesAsync(string repoName, List<string> tags)
    {
        if (tags.Count > MaxTagsToDate)
        {
            return null;
        }

        TagDigests digests;
        ConcurrentDictionary<string, TagImage> createdByDigest;
        lock (TagDatesCacheLock)
        {
            digests = cache.GetOrCreate(GetTagDigestsCacheKey(repoName), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TagDigestsCacheDuration;
                return new TagDigests();
            })!;
            createdByDigest = cache.GetOrCreate(GetImageDatesCacheKey(repoName), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = ImageDatesCacheDuration;
                return new ConcurrentDictionary<string, TagImage>(StringComparer.OrdinalIgnoreCase);
            })!;
        }

        bool IsKnown(string tag) => digests.ByTag.TryGetValue(tag, out var digest) && createdByDigest.ContainsKey(digest);

        if (!tags.All(IsKnown))
        {
            await digests.Reading.WaitAsync();
            try
            {
                var missing = tags.Where(t => !IsKnown(t)).ToList();
                if (missing.Count > 0)
                {
                    await ReadTagDatesAsync(repoName, missing, digests.ByTag, createdByDigest);
                }
            }
            finally
            {
                digests.Reading.Release();
            }
        }

        var dates = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        var images = new Dictionary<string, (string Digest, TagImage Image)>(StringComparer.Ordinal);
        foreach (var tag in tags)
        {
            if (digests.ByTag.TryGetValue(tag, out var digest) && createdByDigest.TryGetValue(digest, out var image))
            {
                images[tag] = (digest, image);
                if (image.CreatedAt is { } date)
                {
                    dates[tag] = date;
                }
            }
        }

        return new TagReadings(dates, images);
    }

    /// <summary>
    /// Reads which image each tag points to and, for images not read before, the build date. A date before
    /// <see cref="RetentionRules.PlaceholderCreationDateCutoff"/> is kept as no date.
    /// </summary>
    private async Task ReadTagDatesAsync(
        string repoName,
        List<string> tags,
        ConcurrentDictionary<string, string> digestByTag,
        ConcurrentDictionary<string, TagImage> createdByDigest)
    {
        using var client = CreateRegistryClient([
            new RegistryAccessEntryDto
            {
                Type = "repository",
                Name = repoName,
                Actions = ["pull"]
            }
        ]);

        // Images whose date is known are handed over as read, so that only the tag's own manifest is requested.
        var images = new ConcurrentDictionary<string, Lazy<Task<ImageDetails>>>(
            createdByDigest.Select(image => KeyValuePair.Create(
                image.Key,
                new Lazy<Task<ImageDetails>>(Task.FromResult(new ImageDetails(
                    image.Value.CreatedAt, [], SizeBytes: image.Value.SizeBytes, Platforms: image.Value.Platforms))))),
            StringComparer.OrdinalIgnoreCase);

        using var throttle = new SemaphoreSlim(RetentionScanParallelism);
        await Task.WhenAll(tags.Select(async tag =>
        {
            await throttle.WaitAsync();
            try
            {
                var (_, resolved, _) = await ResolveRetentionTagAsync(client, repoName, tag, images, CancellationToken.None);
                if (resolved is not null)
                {
                    var image = await images[resolved.Digest].Value;
                    createdByDigest[resolved.Digest] = new TagImage(
                        RetentionRules.HasRealCreationDate(resolved.CreatedAt) ? resolved.CreatedAt : null,
                        image.SizeBytes,
                        image.Platforms ?? []);
                    digestByTag[tag] = resolved.Digest;
                }
            }
            finally
            {
                throttle.Release();
            }
        }));
    }

    /// <summary>Newest build first; tags without a real build date, or that could not be read, follow by name.</summary>
    private static List<string> OrderNewestFirst(List<string> tags, Dictionary<string, DateTime> dates)
        => tags
            .OrderByDescending(t => dates.TryGetValue(t, out var date) ? date : DateTime.MinValue)
            .ThenBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t, StringComparer.Ordinal)
            .ToList();

    public async Task<Result<RegistryManifestDto>> GetManifest(
        string repository,
        string reference,
        int callerId,
        string? platformDigest = null)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            var refTrimmed = reference.Trim();

            if (!RepositoryPatterns.IsValidRepositoryName(repoName))
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            if (!RegistryProtocol.IsValidReference(refTrimmed)
                || (!string.IsNullOrWhiteSpace(platformDigest) && !RegistryProtocol.IsValidDigest(platformDigest.Trim())))
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidManifestReference);
            }

            var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
            if (user is null)
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var (canPull, _, _) = EvaluateUserRepoPermissions(repoName, isAdmin, permissions);
            if (!canPull)
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.Forbidden, ResponseMessages.RegistryRepositoryAccessDenied);
            }

            using var client = CreateRegistryClient([
                new RegistryAccessEntryDto
                {
                    Type = "repository",
                    Name = repoName,
                    Actions = ["pull"]
                }
            ]);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"/v2/{repoName}/manifests/{Uri.EscapeDataString(refTrimmed)}");
            foreach (var accept in RegistryProtocol.ManifestAcceptHeaders)
            {
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            }

            using var response = await client.SendAsync(request);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RegistryManifestNotFound);
            }

            if (!response.IsSuccessStatusCode)
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
            }

            var digest = response.Headers.TryGetValues("Docker-Content-Digest", out var digestValues)
                ? digestValues.FirstOrDefault() ?? string.Empty
                : string.Empty;

            await using var stream = await response.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            var mediaType = root.TryGetProperty("mediaType", out var mtProp)
                ? mtProp.GetString() ?? response.Content.Headers.ContentType?.MediaType ?? string.Empty
                : response.Content.Headers.ContentType?.MediaType ?? string.Empty;

            var schemaVersion = root.TryGetProperty("schemaVersion", out var svProp) && svProp.TryGetInt32(out var sv)
                ? sv
                : 2;

            var dto = new RegistryManifestDto
            {
                Repository = repoName,
                Reference = refTrimmed,
                Digest = digest,
                MediaType = mediaType,
                SchemaVersion = schemaVersion
            };

            // Multi-arch Image Index / Manifest List
            if (root.TryGetProperty("manifests", out var manifestsElement) && manifestsElement.ValueKind == JsonValueKind.Array)
            {
                dto.IsMultiArch = true;
                dto.Platforms = RegistryProtocol.ParsePlatforms(manifestsElement);

                RegistryPlatformDto? targetPlatform = null;
                if (!string.IsNullOrWhiteSpace(platformDigest))
                {
                    targetPlatform = dto.Platforms.FirstOrDefault(p =>
                        string.Equals(p.Digest, platformDigest.Trim(), StringComparison.OrdinalIgnoreCase));
                    if (targetPlatform is null)
                    {
                        return Result<RegistryManifestDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RegistryManifestNotFound);
                    }
                }
                else
                {
                    targetPlatform = RegistryProtocol.SelectDefaultPlatform(dto.Platforms);
                }

                if (targetPlatform is not null && !string.IsNullOrWhiteSpace(targetPlatform.Digest))
                {
                    dto.SelectedPlatformDigest = targetPlatform.Digest;
                    dto.Architecture = targetPlatform.Architecture;
                    dto.Os = targetPlatform.Os;

                    using var platReq = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"/v2/{repoName}/manifests/{Uri.EscapeDataString(targetPlatform.Digest)}");
                    foreach (var accept in RegistryProtocol.ManifestAcceptHeaders)
                    {
                        platReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
                    }

                    using var platRes = await client.SendAsync(platReq);
                    if (platRes.IsSuccessStatusCode)
                    {
                        await using var platStream = await platRes.Content.ReadAsStreamAsync();
                        using var platDoc = await JsonDocument.ParseAsync(platStream);
                        await PopulateSingleManifestLayersAndConfigAsync(client, repoName, platDoc.RootElement, dto);
                    }
                }

                if (dto.TotalSizeBytes == 0)
                {
                    dto.TotalSizeBytes = dto.Platforms.Sum(p => p.Size);
                }

                return Result<RegistryManifestDto>.Success(dto);
            }

            // Single-arch Manifest
            await PopulateSingleManifestLayersAndConfigAsync(client, repoName, root, dto);

            return Result<RegistryManifestDto>.Success(dto);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                ex,
                "Unable to reach upstream Docker Registry while fetching manifest {Repository}:{Reference}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(reference));
            return Result<RegistryManifestDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    /// <summary>
    /// Finds every tag that points to the same image as <paramref name="reference"/>. Deleting an image removes all
    /// of them, on registry:2 and registry:3 alike, so the dashboard names them before a delete is confirmed. It
    /// sends one request per tag, so it is only for callers who may delete: they are the ones who need to know.
    /// </summary>
    public async Task<Result<RegistryManifestTagsDto>> GetManifestTags(string repository, string reference, int callerId)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            var refTrimmed = reference.Trim();

            if (!RepositoryPatterns.IsValidRepositoryName(repoName))
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            if (!RegistryProtocol.IsValidReference(refTrimmed))
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidManifestReference);
            }

            var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
            if (user is null)
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var (_, _, canDelete) = EvaluateUserRepoPermissions(repoName, isAdmin, permissions);
            if (!canDelete)
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.Forbidden, ResponseMessages.RegistryRepositoryAccessDenied);
            }

            using var client = CreateRegistryClient([
                new RegistryAccessEntryDto
                {
                    Type = "repository",
                    Name = repoName,
                    Actions = ["pull"]
                }
            ]);

            var (found, digest) = await HeadManifestDigestAsync(client, repoName, refTrimmed);
            if (!found)
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RegistryManifestNotFound);
            }

            if (digest is null)
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
            }

            // Read fresh, not from the cache: a tag pushed a moment ago would go with the image too.
            var (tags, truncated) = await RegistryProtocol.FetchAllTagsAsync(client, repoName);
            if (tags is null)
            {
                return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
            }

            using var throttle = new SemaphoreSlim(TagLookupParallelism);
            var lookups = await Task.WhenAll(tags.Select(async tag =>
            {
                await throttle.WaitAsync();
                try
                {
                    return (Tag: tag, Lookup: await HeadManifestDigestAsync(client, repoName, tag));
                }
                finally
                {
                    throttle.Release();
                }
            }));

            return Result<RegistryManifestTagsDto>.Success(new RegistryManifestTagsDto
            {
                Repository = repoName,
                Reference = refTrimmed,
                Digest = digest,
                Tags = lookups
                    .Where(l => string.Equals(l.Lookup.Digest, digest, StringComparison.OrdinalIgnoreCase))
                    .Select(l => l.Tag)
                    .Order(StringComparer.Ordinal)
                    .ToList(),
                // A tag that is gone (not found) was checked: it cannot go with the image.
                AllTagsChecked = !truncated && lookups.All(l => !l.Lookup.Found || l.Lookup.Digest is not null)
            });
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                ex,
                "Unable to reach upstream Docker Registry while finding the tags of {Repository}:{Reference}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(reference));
            return Result<RegistryManifestTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    /// <summary>
    /// The digest a tag or digest resolves to, from a HEAD request. Found is false when the registry does not know
    /// the reference; Digest is null when it could not be read.
    /// </summary>
    private async Task<(bool Found, string? Digest)> HeadManifestDigestAsync(HttpClient client, string repoName, string reference)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Head, $"/v2/{repoName}/manifests/{Uri.EscapeDataString(reference)}");
            AddManifestAcceptHeaders(request);

            using var response = await client.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return (false, null);
            }

            var digest = response.IsSuccessStatusCode && response.Headers.TryGetValues("Docker-Content-Digest", out var values)
                ? values.FirstOrDefault()
                : null;

            return (true, RegistryProtocol.IsValidDigest(digest) ? digest : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(ex, "Unable to read {Repository}:{Reference}", LogSanitizer.Clean(repoName), LogSanitizer.Clean(reference));
            return (true, null);
        }
    }

    public async Task<Result> DeleteManifest(string repository, string reference, int callerId, IPAddress? clientAddress)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            var refTrimmed = reference.Trim();

            if (!RepositoryPatterns.IsValidRepositoryName(repoName))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            if (!RegistryProtocol.IsValidReference(refTrimmed))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidManifestReference);
            }

            var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
            if (user is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var (_, _, canDelete) = EvaluateUserRepoPermissions(repoName, isAdmin, permissions);
            if (!canDelete)
            {
                return Result.Failure(RepositoryStatus.Forbidden, ResponseMessages.RegistryRepositoryAccessDenied);
            }

            return await DeleteManifestCoreAsync(repoName, refTrimmed, new AuditActor(user.Id, user.Username), clientAddress, notify: true);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                ex,
                "Unable to reach upstream Docker Registry while deleting manifest {Repository}:{Reference}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(reference));
            return Result.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
    }

    /// <summary>
    /// Deletes an image by digest on behalf of retention, attributed to <paramref name="actor"/>: the admin who
    /// started the run, or "system" for scheduled runs. Callers are authorised already. No notification is sent for
    /// the image: the run sends one summary for all of them.
    /// </summary>
    internal async Task<Result> DeleteManifestForRetentionAsync(string repository, string digest, AuditActor actor, IPAddress? clientAddress)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            if (!RepositoryPatterns.IsValidRepositoryName(repoName) || !RegistryProtocol.IsValidDigest(digest))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidManifestReference);
            }

            return await DeleteManifestCoreAsync(repoName, digest, actor, clientAddress, notify: false);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(
                ex,
                "Unable to reach upstream Docker Registry while deleting manifest {Repository}@{Digest}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(digest));
            return Result.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An unexpected error occurred while deleting manifest {Repository}@{Digest}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(digest));
            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    private async Task<Result> DeleteManifestCoreAsync(string repoName, string refTrimmed, AuditActor actor, IPAddress? clientAddress, bool notify)
    {
        using var client = CreateRegistryClient([
            new RegistryAccessEntryDto
            {
                Type = "repository",
                Name = repoName,
                Actions = ["pull", "delete"]
            }
        ]);

        var digest = refTrimmed;

        if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, $"/v2/{repoName}/manifests/{Uri.EscapeDataString(refTrimmed)}");
            foreach (var accept in RegistryProtocol.ManifestAcceptHeaders)
            {
                headReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
            }

            using var headRes = await client.SendAsync(headReq);
            if (headRes.StatusCode == HttpStatusCode.NotFound)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RegistryManifestNotFound);
            }

            if (!headRes.IsSuccessStatusCode
                || !headRes.Headers.TryGetValues("Docker-Content-Digest", out var digestValues)
                || string.IsNullOrWhiteSpace(digestValues.FirstOrDefault()))
            {
                return Result.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
            }

            digest = digestValues.First();
        }

        using var deleteRes = await client.DeleteAsync($"/v2/{repoName}/manifests/{Uri.EscapeDataString(digest)}");

        if (deleteRes.StatusCode == HttpStatusCode.NotFound)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RegistryManifestNotFound);
        }

        if (!deleteRes.IsSuccessStatusCode)
        {
            return Result.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }

        InvalidateRepositoryCache(repoName);

        audit.Record(
            AuditLogEnums.Description.Manifest_Deleted,
            repository: $"{repoName}:{refTrimmed}",
            actions: "delete",
            actor: actor,
            clientAddress: clientAddress);

        await context.SaveChangesAsync();

        if (notify)
        {
            webhookQueue.Enqueue("delete", actor.Username, repoName, refTrimmed);
        }

        return Result.Success();
    }

    public async Task<Result<RegistryGarbageCollectionStatusDto>> GetGarbageCollectionStatus()
    {
        var gcAckDescription = nameof(AuditLogEnums.Description.Garbage_Collection_Acknowledged);
        var deletedDescription = nameof(AuditLogEnums.Description.Manifest_Deleted);

        var lastAck = await context.AuditLogs
            .AsNoTracking()
            .Where(l => l.Description == gcAckDescription)
            .OrderByDescending(l => l.Id)
            .FirstOrDefaultAsync();

        var deletedQuery = context.AuditLogs
            .AsNoTracking()
            .Where(l => l.Description == deletedDescription);

        if (lastAck is not null)
        {
            deletedQuery = deletedQuery.Where(l => l.Id > lastAck.Id);
        }

        var pendingCount = await deletedQuery.CountAsync();
        var lastDeleted = pendingCount > 0
            ? await deletedQuery.OrderByDescending(l => l.Id).Select(l => (DateTime?)l.CreatedAt).FirstOrDefaultAsync()
            : null;

        return Result<RegistryGarbageCollectionStatusDto>.Success(new RegistryGarbageCollectionStatusDto
        {
            PendingDeletedManifestsCount = pendingCount,
            LastDeletedAt = lastDeleted,
            LastAcknowledgedAt = lastAck?.CreatedAt,
            LastAcknowledgedBy = lastAck?.Username
        });
    }

    public async Task<Result<RegistryGarbageCollectionStatusDto>> AcknowledgeGarbageCollection(int callerId, IPAddress? clientAddress)
    {
        var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId);
        if (user is null)
        {
            return Result<RegistryGarbageCollectionStatusDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        audit.Record(
            AuditLogEnums.Description.Garbage_Collection_Acknowledged,
            repository: "registry",
            actions: "gc",
            actor: new AuditActor(user.Id, user.Username),
            clientAddress: clientAddress);

        await context.SaveChangesAsync();

        return await GetGarbageCollectionStatus();
    }

    private async Task PopulateSingleManifestLayersAndConfigAsync(
        HttpClient client,
        string repoName,
        JsonElement root,
        RegistryManifestDto dto)
    {
        if (root.TryGetProperty("layers", out var layersElement) && layersElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var layer in layersElement.EnumerateArray())
            {
                var lDigest = layer.TryGetProperty("digest", out var ldProp) ? ldProp.GetString() ?? string.Empty : string.Empty;
                var lMedia = layer.TryGetProperty("mediaType", out var lmProp) ? lmProp.GetString() ?? string.Empty : string.Empty;
                var lSize = layer.TryGetProperty("size", out var lsProp) && lsProp.TryGetInt64(out var lsz) ? lsz : 0L;

                dto.Layers.Add(new RegistryLayerDto
                {
                    Digest = lDigest,
                    MediaType = lMedia,
                    Size = lSize
                });
            }

            dto.TotalSizeBytes = dto.Layers.Sum(l => l.Size);
        }

        if (root.TryGetProperty("config", out var configElement)
            && configElement.ValueKind == JsonValueKind.Object
            && configElement.TryGetProperty("digest", out var configDigestProp))
        {
            var configDigest = configDigestProp.GetString();
            if (!string.IsNullOrWhiteSpace(configDigest))
            {
                await PopulateConfigDetailsAsync(client, repoName, configDigest, dto);
            }
        }
    }

    private async Task PopulateConfigDetailsAsync(HttpClient client, string repoName, string configDigest, RegistryManifestDto dto)
    {
        try
        {
            using var configRes = await RegistryProtocol.GetImageConfigAsync(client, repoName, configDigest);
            if (!configRes.IsSuccessStatusCode)
            {
                return;
            }

            await using var stream = await configRes.Content.ReadAsStreamAsync();
            using var doc = await JsonDocument.ParseAsync(stream);
            var root = doc.RootElement;

            if (root.TryGetProperty("architecture", out var archProp))
            {
                dto.Architecture = archProp.GetString() ?? string.Empty;
            }

            if (root.TryGetProperty("os", out var osProp))
            {
                dto.Os = osProp.GetString() ?? string.Empty;
            }

            if (RegistryProtocol.TryParseCreated(root, out var createdAt))
            {
                dto.CreatedAt = createdAt;
            }

            if (root.TryGetProperty("config", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
            {
                if (cfg.TryGetProperty("Entrypoint", out var ep) && ep.ValueKind == JsonValueKind.Array)
                {
                    dto.Entrypoint = ep.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList();
                }

                if (cfg.TryGetProperty("Cmd", out var cmd) && cmd.ValueKind == JsonValueKind.Array)
                {
                    dto.Cmd = cmd.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList();
                }

                if (cfg.TryGetProperty("Env", out var env) && env.ValueKind == JsonValueKind.Array)
                {
                    dto.Env = env.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(x => x.Length > 0).ToList();
                }

                if (cfg.TryGetProperty("ExposedPorts", out var ports) && ports.ValueKind == JsonValueKind.Object)
                {
                    dto.ExposedPorts = ports.EnumerateObject().Select(p => p.Name).ToList();
                }
            }
        }
        catch
        {
            // Non-critical metadata enrichment for display; retention reads dates through its own scan.
        }
    }

    private HttpClient CreateRegistryClient(List<RegistryAccessEntryDto> accessEntries)
    {
        var (jwt, _, _) = tokenSigner.CreateToken(InternalRegistryActor, _options.Service, accessEntries);
        var client = httpClientFactory.CreateClient("DockerRegistry");
        client.BaseAddress = new Uri(_options.RegistryUrl.TrimEnd('/'));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        return client;
    }

    private async Task<(User? User, List<RepositoryPermission> Permissions, bool IsAdmin)> LoadCallerPermissions(int callerId)
    {
        var user = await context.Users
            .AsNoTracking()
            .Include(u => u.UserType)
            .FirstOrDefaultAsync(u => u.Id == callerId);

        if (user is null)
        {
            return (null, [], false);
        }

        var isAdmin = string.Equals(user.UserType?.Type, Roles.Admin, StringComparison.OrdinalIgnoreCase);
        var permissions = isAdmin
            ? []
            : await RepositoryPermissionRepository.GetEffectivePermissionsForUserAsync(context, user.Id, user.Username);

        return (user, permissions, isAdmin);
    }

    private static RepositoryAccess EvaluateUserRepoPermissions(
        string repositoryName,
        bool isAdmin,
        List<RepositoryPermission> permissions)
        => isAdmin ? RepositoryAccess.Full : RepositoryAccess.For(repositoryName, permissions);


}

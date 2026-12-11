using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    [GeneratedRegex(@"^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$", RegexOptions.Compiled)]
    private static partial Regex OciTagRegex();

    [GeneratedRegex(@"^[a-z0-9]+(?:[+._-][a-z0-9]+)*:[0-9a-fA-F]{32,128}$", RegexOptions.Compiled)]
    private static partial Regex OciDigestRegex();

    internal static bool IsValidDigest(string? digest)
        => !string.IsNullOrWhiteSpace(digest) && OciDigestRegex().IsMatch(digest);

    internal static bool IsValidReference(string? reference)
        => !string.IsNullOrWhiteSpace(reference)
           && (OciTagRegex().IsMatch(reference) || OciDigestRegex().IsMatch(reference));
    internal const string InternalRegistryActor = "mobyguard-ui";
    private const string CatalogCacheKey = "registry:catalog:repositories";
    private static readonly TimeSpan CatalogCacheDuration = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TagsCacheDuration = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim CatalogLock = new(1, 1);

    private static string GetTagsCacheKey(string repoName) => $"registry:tags:{repoName.ToLowerInvariant()}";

    public void InvalidateRepositoryCache(string? repositoryName = null)
    {
        cache.Remove(CatalogCacheKey);
        if (!string.IsNullOrWhiteSpace(repositoryName))
        {
            cache.Remove(GetTagsCacheKey(repositoryName.Trim().Trim('/')));
        }
    }

    private static readonly string[] ManifestAcceptHeaders =
    [
        "application/vnd.oci.image.index.v1+json",
        "application/vnd.oci.image.manifest.v1+json",
        "application/vnd.docker.distribution.manifest.list.v2+json",
        "application/vnd.docker.distribution.manifest.v2+json"
    ];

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
                .Select(g => new { Repository = g.Key, PullCount = g.Sum(p => p.PullCount), LastPulledAt = g.Max(p => p.LastPulledAt) })
                .ToDictionaryAsync(t => t.Repository, StringComparer.Ordinal);

            foreach (var repository in repositories)
            {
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
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while listing registry repositories for user {CallerId}", callerId);
            return Result<List<RegistryRepositoryDto>>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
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

                        var linkNext = ExtractNextLink(response.Headers);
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
            if (!RepositoryPermissionRepository.IsValidRepositoryName(repoName))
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

                (tags, _) = await FetchAllTagsAsync(client, repoName);
                if (tags is null)
                {
                    return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
                }

                cache.Set(tagsCacheKey, tags, TagsCacheDuration);
            }

            var pulls = await context.ImagePullCounts
                .AsNoTracking()
                .Where(p => p.Repository == repoName)
                .ToListAsync();
            var currentTags = tags.ToHashSet(StringComparer.Ordinal);

            return Result<RegistryRepositoryTagsDto>.Success(new RegistryRepositoryTagsDto
            {
                Repository = repoName,
                Tags = tags,
                CanPush = canPush,
                CanDelete = canDelete,
                PullCount = pulls.Sum(p => p.PullCount),
                LastPulledAt = pulls.Count > 0 ? pulls.Max(p => p.LastPulledAt) : null,
                TagPulls = pulls
                    .Where(p => currentTags.Contains(p.Reference))
                    .Select(p => new RegistryTagPullsDto { Tag = p.Reference, PullCount = p.PullCount, LastPulledAt = p.LastPulledAt })
                    .ToList()
            });
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Unable to reach upstream Docker Registry while fetching tags for {Repository}", LogSanitizer.Clean(repository));
            return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.BadGateway, ResponseMessages.RegistryUpstreamError);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while listing tags for repository {Repository}", LogSanitizer.Clean(repository));
            return Result<RegistryRepositoryTagsDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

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

            if (!RepositoryPermissionRepository.IsValidRepositoryName(repoName))
            {
                return Result<RegistryManifestDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            if (!IsValidReference(refTrimmed)
                || (!string.IsNullOrWhiteSpace(platformDigest) && !IsValidDigest(platformDigest.Trim())))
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
            foreach (var accept in ManifestAcceptHeaders)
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
                dto.Platforms = ParsePlatforms(manifestsElement);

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
                    targetPlatform = SelectDefaultPlatform(dto.Platforms);
                }

                if (targetPlatform is not null && !string.IsNullOrWhiteSpace(targetPlatform.Digest))
                {
                    dto.SelectedPlatformDigest = targetPlatform.Digest;
                    dto.Architecture = targetPlatform.Architecture;
                    dto.Os = targetPlatform.Os;

                    using var platReq = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"/v2/{repoName}/manifests/{Uri.EscapeDataString(targetPlatform.Digest)}");
                    foreach (var accept in ManifestAcceptHeaders)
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
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An unexpected error occurred while fetching manifest {Repository}:{Reference}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(reference));
            return Result<RegistryManifestDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result> DeleteManifest(string repository, string reference, int callerId, IPAddress? clientAddress)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            var refTrimmed = reference.Trim();

            if (!RepositoryPermissionRepository.IsValidRepositoryName(repoName))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
            }

            if (!IsValidReference(refTrimmed))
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

            return await DeleteManifestCoreAsync(repoName, refTrimmed, new AuditActor(user.Id, user.Username), clientAddress);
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
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An unexpected error occurred while deleting manifest {Repository}:{Reference}",
                LogSanitizer.Clean(repository),
                LogSanitizer.Clean(reference));
            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    /// <summary>
    /// Deletes an image by digest on behalf of retention, attributed to <paramref name="actor"/>: the admin who
    /// started the run, or "system" for scheduled runs. Callers are authorised already.
    /// </summary>
    internal async Task<Result> DeleteManifestForRetentionAsync(string repository, string digest, AuditActor actor, IPAddress? clientAddress)
    {
        try
        {
            var repoName = repository.Trim().Trim('/');
            if (!RepositoryPermissionRepository.IsValidRepositoryName(repoName) || !IsValidDigest(digest))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidManifestReference);
            }

            return await DeleteManifestCoreAsync(repoName, digest, actor, clientAddress);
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

    private async Task<Result> DeleteManifestCoreAsync(string repoName, string refTrimmed, AuditActor actor, IPAddress? clientAddress)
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
            foreach (var accept in ManifestAcceptHeaders)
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

        webhookQueue.Enqueue("delete", actor.Username, repoName, refTrimmed);

        return Result.Success();
    }

    public async Task<Result<RegistryWebhookResultDto>> ProcessWebhookEvents(
        RegistryEventEnvelopeDto? envelope,
        string? providedSecret,
        IPAddress? callerAddress)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(_options.WebhookSecret) || string.IsNullOrEmpty(providedSecret))
            {
                return Result<RegistryWebhookResultDto>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
            }

            var expectedBytes = Encoding.UTF8.GetBytes(_options.WebhookSecret);
            var actualBytes = Encoding.UTF8.GetBytes(providedSecret);
            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes))
            {
                return Result<RegistryWebhookResultDto>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
            }

            if (envelope?.Events is null || envelope.Events.Count == 0)
            {
                return Result<RegistryWebhookResultDto>.Success(new RegistryWebhookResultDto { ProcessedEvents = 0 });
            }

            var actorNames = envelope.Events
                .Select(e => e.Actor?.Name?.Trim())
                .Where(name => !string.IsNullOrWhiteSpace(name) && !string.Equals(name, InternalRegistryActor, StringComparison.OrdinalIgnoreCase))
                .Select(name => name!.ToLowerInvariant())
                .Distinct()
                .ToList();

            var actorUserIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (actorNames.Count > 0)
            {
                var matchedUsers = await context.Users
                    .AsNoTracking()
                    .Where(u => actorNames.Contains(u.Username.ToLower()))
                    .Select(u => new { u.Id, u.Username })
                    .ToListAsync();

                foreach (var matched in matchedUsers)
                {
                    actorUserIds[matched.Username] = matched.Id;
                }
            }

            var processed = 0;
            var processedEventIds = new List<string>();
            var pullCounts = new PullCountBatch(cache);
            var outboundNotifications = new List<(string Action, string Actor, string RepoName, string Reference)>();

            foreach (var ev in envelope.Events)
            {
                if (ev.Target is null || string.IsNullOrWhiteSpace(ev.Target.Repository))
                {
                    continue;
                }

                // The registry resends a whole batch when MobyGuard's answer is slow or lost. Events it already
                // recorded are acknowledged again without writing a second audit row or notification.
                var eventId = ev.Id?.Trim() ?? string.Empty;
                if (eventId.Length > 0 && (cache.TryGetValue(GetProcessedEventCacheKey(eventId), out _) || processedEventIds.Contains(eventId)))
                {
                    continue;
                }

                var actorName = ev.Actor?.Name?.Trim();
                if (string.Equals(actorName, InternalRegistryActor, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var action = ev.Action?.Trim().ToLowerInvariant() ?? string.Empty;
                if (!IsManifestOrTagEvent(action, ev.Target))
                {
                    continue;
                }

                var tag = ev.Target.Tag?.Trim() ?? string.Empty;
                var digest = ev.Target.Digest?.Trim() ?? string.Empty;
                var requestId = ev.Request?.Id?.Trim() ?? string.Empty;

                // A delete carrying only a tag is the registry removing that tag. When it follows a delete by digest
                // in the same HTTP request, it is one of the tags that went with that image; otherwise someone
                // deleted the tag on its own (registry:3), which leaves the image in place.
                string? deletedWithDigest = null;
                AuditLogEnums.Description? description = action switch
                {
                    "push" => AuditLogEnums.Description.Manifest_Pushed,
                    "pull" => AuditLogEnums.Description.Manifest_Pulled,
                    "delete" when tag.Length > 0 => AuditLogEnums.Description.Tag_Deleted,
                    "delete" => AuditLogEnums.Description.Manifest_Deleted,
                    _ => null
                };

                if (!description.HasValue)
                {
                    continue;
                }

                var repoName = ev.Target.Repository.Trim().Trim('/');
                var reference = tag.Length > 0 ? tag : digest;

                if (description == AuditLogEnums.Description.Manifest_Deleted && requestId.Length > 0)
                {
                    cache.Set(GetDeleteRequestCacheKey(requestId), digest, DeleteRequestCorrelationWindow);
                }
                else if (description == AuditLogEnums.Description.Tag_Deleted && requestId.Length > 0)
                {
                    deletedWithDigest = cache.Get<string>(GetDeleteRequestCacheKey(requestId));
                }

                if (action is "push" or "delete")
                {
                    InvalidateRepositoryCache(repoName);
                }

                var extractedIp = ExtractClientIpFromAddr(ev.Request?.Addr);
                var eventIp = extractedIp is not null && IPAddress.TryParse(extractedIp, out var parsedEventIp)
                    ? parsedEventIp
                    : callerAddress;

                var actorDisplay = !string.IsNullOrWhiteSpace(actorName) ? actorName : AuditService.AnonymousActor;
                int? actorUserId = !string.IsNullOrWhiteSpace(actorName) && actorUserIds.TryGetValue(actorName, out var matchedId)
                    ? matchedId
                    : null;

                audit.Record(
                    description.Value,
                    repository: !string.IsNullOrWhiteSpace(reference) ? $"{repoName}:{reference}" : repoName,
                    actions: action,
                    details: description == AuditLogEnums.Description.Tag_Deleted
                        ? deletedWithDigest is not null
                            ? $"Removed together with image {deletedWithDigest}"
                            : "Tag removed; the image it pointed to was not deleted"
                        : null,
                    actor: new AuditActor(actorUserId, actorDisplay),
                    clientAddress: eventIp);

                if (action == "pull")
                {
                    pullCounts.Observe(
                        repoName,
                        tag,
                        digest,
                        ev.Request?.Method,
                        $"{actorDisplay}|{AuditService.FormatIp(eventIp)}|{ev.Request?.UserAgent}",
                        ev.Timestamp?.ToUniversalTime() ?? DateTime.UtcNow);
                }

                // Notify once per tagged push: a multi-platform `buildx --push` also pushes each platform manifest
                // and attestation without a tag. The image delete already produced a notification, so the tags the
                // registry reports removing along with it would only repeat it.
                if ((action == "push" && tag.Length > 0) || (action == "delete" && deletedWithDigest is null))
                {
                    outboundNotifications.Add((action, actorDisplay, repoName, reference));
                }

                if (eventId.Length > 0)
                {
                    processedEventIds.Add(eventId);
                }

                processed++;
            }

            if (processed > 0)
            {
                // Audit rows and pull counts are stored in one transaction: if either fails, the registry resends the
                // batch and finds neither half-written.
                await using var transaction = pullCounts.HasCounts ? await context.Database.BeginTransactionAsync() : null;
                await context.SaveChangesAsync();
                if (transaction is not null)
                {
                    await SavePullCountsAsync(pullCounts);
                    await transaction.CommitAsync();
                }

                pullCounts.Commit();

                // Remember the events only once they are stored, so a batch that failed to save is processed again
                // when the registry retries it.
                foreach (var eventId in processedEventIds)
                {
                    cache.Set(GetProcessedEventCacheKey(eventId), true, ProcessedEventRetention);
                }

                foreach (var item in outboundNotifications)
                {
                    webhookQueue.Enqueue(item.Action, item.Actor, item.RepoName, item.Reference);
                }
            }

            return Result<RegistryWebhookResultDto>.Success(new RegistryWebhookResultDto
            {
                ProcessedEvents = processed
            });
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while processing registry webhook events");
            return Result<RegistryWebhookResultDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    /// <summary>How long a processed registry event id is remembered, to ignore the registry resending it.</summary>
    private static readonly TimeSpan ProcessedEventRetention = TimeSpan.FromHours(1);

    private static string GetProcessedEventCacheKey(string eventId) => $"registry:event:{eventId}";

    /// <summary>How long a delete by digest is remembered, to recognise the tag removals the registry sends after it.</summary>
    private static readonly TimeSpan DeleteRequestCorrelationWindow = TimeSpan.FromMinutes(10);

    private static string GetDeleteRequestCacheKey(string requestId) => $"registry:delete-request:{requestId}";

    /// <summary>
    /// Keeps manifest and tag events and drops blob (layer) traffic. Pushes and pulls name a manifest media type.
    /// Deletes carry no media type at all on registry:2 or registry:3: deleting an image by digest sends one event
    /// with only the digest, followed by one event per removed tag with only the tag. A blob deleted through the
    /// API looks the same as an image deleted by digest; that is rare (garbage collection sends no events), so it
    /// is recorded as a deleted image rather than dropping every delete made outside MobyGuard.
    /// </summary>
    internal static bool IsManifestOrTagEvent(string action, RegistryEventTargetDto target)
    {
        if (action == "delete")
        {
            return !string.IsNullOrWhiteSpace(target.Tag) || IsValidDigest(target.Digest?.Trim());
        }

        var mediaType = target.MediaType ?? string.Empty;
        return mediaType.Contains("manifest", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("index", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(target.Tag);
    }

    public async Task<Result<RegistryGarbageCollectionStatusDto>> GetGarbageCollectionStatus()
    {
        try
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
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while reading garbage collection status");
            return Result<RegistryGarbageCollectionStatusDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<RegistryGarbageCollectionStatusDto>> AcknowledgeGarbageCollection(int callerId, IPAddress? clientAddress)
    {
        try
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
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while acknowledging garbage collection");
            return Result<RegistryGarbageCollectionStatusDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    private static string? ExtractClientIpFromAddr(string? addr)
    {
        if (string.IsNullOrWhiteSpace(addr))
        {
            return null;
        }

        var trimmed = addr.Trim();
        if (trimmed.StartsWith('['))
        {
            var closeBracket = trimmed.IndexOf(']');
            if (closeBracket > 1)
            {
                return trimmed[1..closeBracket];
            }
        }

        var lastColon = trimmed.LastIndexOf(':');
        if (lastColon > 0 && trimmed.IndexOf(':') == lastColon)
        {
            return trimmed[..lastColon];
        }

        return trimmed;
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
            using var configRes = await client.GetAsync($"/v2/{repoName}/blobs/{Uri.EscapeDataString(configDigest)}");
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

            if (TryParseCreated(root, out var createdAt))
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

    /// <summary>
    /// Lists every tag of a repository, following pagination. Tags is null when the registry fails; Truncated is
    /// true when the page limit stopped the listing early.
    /// </summary>
    private static async Task<(List<string>? Tags, bool Truncated)> FetchAllTagsAsync(HttpClient client, string repoName)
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

    private static (bool CanPull, bool CanPush, bool CanDelete) EvaluateUserRepoPermissions(
        string repositoryName,
        bool isAdmin,
        List<RepositoryPermission> permissions)
    {
        if (isAdmin)
        {
            return (true, true, true);
        }

        bool canPull = false;
        bool canPush = false;
        bool canDelete = false;

        foreach (var p in permissions)
        {
            if (RepositoryPermissionRepository.PatternMatchesRepository(p.RepositoryPattern, repositoryName))
            {
                canPull |= p.CanPull;
                canPush |= p.CanPush;
                canDelete |= p.CanDelete;
            }
        }

        return (canPull, canPush, canDelete);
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

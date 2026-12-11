using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using MobyGuard.Classes;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;
using MobyGuard.Services;
using Microsoft.EntityFrameworkCore;

namespace MobyGuard.Repos;

/// <summary>
/// Records what the registry reports through its notifications: pushes, pulls and deletes become audit entries,
/// pull counts and outbound notifications.
/// </summary>
public partial class RegistryEventRepository(
    DatabaseContext context,
    IMemoryCache cache,
    IOptions<RegistryTokenOptions> registryOptions,
    RegistryRepository registry,
    OutboundWebhookQueue webhookQueue,
    AuditService audit)
{
    private readonly RegistryTokenOptions _options = registryOptions.Value;

    public async Task<Result<RegistryWebhookResultDto>> ProcessEvents(
        RegistryEventEnvelopeDto? envelope,
        string? providedSecret,
        IPAddress? callerAddress)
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
            .Where(name => !string.IsNullOrWhiteSpace(name) && !string.Equals(name, RegistryRepository.InternalRegistryActor, StringComparison.OrdinalIgnoreCase))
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
            if (string.Equals(actorName, RegistryRepository.InternalRegistryActor, StringComparison.OrdinalIgnoreCase))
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
                registry.InvalidateRepositoryCache(repoName);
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
            return !string.IsNullOrWhiteSpace(target.Tag) || RegistryProtocol.IsValidDigest(target.Digest?.Trim());
        }

        var mediaType = target.MediaType ?? string.Empty;
        return mediaType.Contains("manifest", StringComparison.OrdinalIgnoreCase)
            || mediaType.Contains("index", StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrWhiteSpace(target.Tag);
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
}

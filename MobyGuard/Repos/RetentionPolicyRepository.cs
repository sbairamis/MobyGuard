using System.IO.Enumeration;
using System.Linq.Expressions;
using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RetentionPolicyDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Services;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public class RetentionPolicyRepository(
    DatabaseContext context,
    RegistryRepository registryRepository,
    OutboundWebhookQueue webhookQueue,
    AuditService audit,
    RetentionRunGate runGate,
    RetentionRunTracker runTracker,
    IServiceScopeFactory scopeFactory,
    ILogger<RetentionPolicyRepository> logger)
{
    private const string ActionError = "Error";

    public async Task<Result<List<RetentionPolicyDto>>> GetAll()
    {
        try
        {
            var policies = await context.RetentionPolicies
                .AsNoTracking()
                .OrderBy(p => p.Id)
                .Select(ToDto)
                .ToListAsync();

            return Result<List<RetentionPolicyDto>>.Success(policies);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while fetching retention policies.");
            return Result<List<RetentionPolicyDto>>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<RetentionPolicyDto>> GetById(int id)
    {
        try
        {
            var policy = await context.RetentionPolicies
                .AsNoTracking()
                .Where(p => p.Id == id)
                .Select(ToDto)
                .FirstOrDefaultAsync();

            if (policy is null)
            {
                return Result<RetentionPolicyDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
            }

            return Result<RetentionPolicyDto>.Success(policy);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while fetching retention policy {Id}.", id);
            return Result<RetentionPolicyDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<RetentionPolicyDto>> Add(SaveRetentionPolicyDto dto)
    {
        try
        {
            var validationError = ValidateDto(dto, out var normalizedName, out var normalizedPattern, out var normalizedProtected);
            if (validationError is not null)
            {
                return Result<RetentionPolicyDto>.Failure(RepositoryStatus.BadRequest, validationError);
            }

            if (await context.RetentionPolicies.AnyAsync(p => p.Name == normalizedName))
            {
                return Result<RetentionPolicyDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.RetentionPolicyExists);
            }

            var entity = new RetentionPolicy
            {
                Name = normalizedName,
                RepositoryPattern = normalizedPattern,
                KeepLastCount = dto.KeepLastCount,
                MaxAgeDays = dto.MaxAgeDays,
                ProtectedTagPatterns = normalizedProtected,
                IsEnabled = dto.IsEnabled,
                RunIntervalHours = dto.RunIntervalHours,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };
            entity.NextRunAt = ComputeNextRunAt(entity, entity.CreatedAt);

            context.RetentionPolicies.Add(entity);

            audit.Record(
                AuditLogEnums.Description.Retention_Policy_Created,
                target: entity.Name,
                repository: entity.RepositoryPattern,
                details: DescribePolicy(entity));

            await context.SaveChangesAsync();

            return Result<RetentionPolicyDto>.Success(MapToDto(entity));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while creating retention policy '{Name}'.", LogSanitizer.Clean(dto.Name));
            return Result<RetentionPolicyDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result> Update(int id, SaveRetentionPolicyDto dto)
    {
        try
        {
            var entity = await context.RetentionPolicies.FindAsync(id);
            if (entity is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
            }

            var validationError = ValidateDto(dto, out var normalizedName, out var normalizedPattern, out var normalizedProtected);
            if (validationError is not null)
            {
                return Result.Failure(RepositoryStatus.BadRequest, validationError);
            }

            if (await context.RetentionPolicies.AnyAsync(p => p.Id != id && p.Name == normalizedName))
            {
                return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.RetentionPolicyExists);
            }

            var changeDetails = AuditService.Diff(
                ("name", entity.Name, normalizedName),
                ("pattern", entity.RepositoryPattern, normalizedPattern),
                ("keepLast", entity.KeepLastCount, dto.KeepLastCount),
                ("maxAgeDays", entity.MaxAgeDays, dto.MaxAgeDays),
                ("protected", entity.ProtectedTagPatterns, normalizedProtected),
                ("intervalHours", entity.RunIntervalHours, dto.RunIntervalHours),
                ("enabled", entity.IsEnabled, dto.IsEnabled));

            // Enabling, rescheduling or making a policy scheduled restarts its clock: the first automatic run is
            // one interval from now, never immediately.
            var scheduleChanged = entity.IsEnabled != dto.IsEnabled
                                  || entity.RunIntervalHours != dto.RunIntervalHours
                                  || entity.NextRunAt is null;

            entity.Name = normalizedName;
            entity.RepositoryPattern = normalizedPattern;
            entity.KeepLastCount = dto.KeepLastCount;
            entity.MaxAgeDays = dto.MaxAgeDays;
            entity.ProtectedTagPatterns = normalizedProtected;
            entity.IsEnabled = dto.IsEnabled;
            entity.RunIntervalHours = dto.RunIntervalHours;
            entity.UpdatedAt = DateTime.UtcNow;
            if (scheduleChanged)
            {
                entity.NextRunAt = ComputeNextRunAt(entity, entity.UpdatedAt);
            }

            if (changeDetails.Length > 0)
            {
                audit.Record(
                    AuditLogEnums.Description.Retention_Policy_Updated,
                    target: entity.Name,
                    repository: entity.RepositoryPattern,
                    details: changeDetails);
            }

            await context.SaveChangesAsync();

            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while updating retention policy {Id}.", id);
            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result> DeleteById(int id)
    {
        try
        {
            var entity = await context.RetentionPolicies.FindAsync(id);
            if (entity is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
            }

            context.RetentionPolicies.Remove(entity);

            audit.Record(
                AuditLogEnums.Description.Retention_Policy_Deleted,
                target: entity.Name,
                repository: entity.RepositoryPattern,
                details: DescribePolicy(entity));

            await context.SaveChangesAsync();

            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while deleting retention policy {Id}.", id);
            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    private static readonly AuditActor ScheduledRunActor = new(null, AuditService.SystemActor);

    /// <summary>
    /// Starts a run of the policy for the dashboard and returns at once; the run continues in the background and is
    /// followed through <see cref="GetRun"/>. Unknown policies and a live run while another is deleting are refused
    /// here, before anything starts.
    /// </summary>
    public async Task<Result<RetentionRunDto>> StartRun(
        int id,
        bool dryRun,
        int callerId,
        IPAddress? clientAddress)
    {
        IDisposable? runLease = null;
        try
        {
            var caller = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId);
            if (caller is null)
            {
                return Result<RetentionRunDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var policy = await context.RetentionPolicies.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id);
            if (policy is null)
            {
                return Result<RetentionRunDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
            }

            // Dry runs only read, so they may overlap; a live run holds the gate until the background work ends.
            runLease = dryRun ? null : runGate.TryEnter();
            if (!dryRun && runLease is null)
            {
                return Result<RetentionRunDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.RetentionRunInProgress);
            }

            var actor = new AuditActor(caller.Id, caller.Username);
            var run = runTracker.Start(policy.Id, policy.Name, dryRun, actor.Username);

            // The background run owns the lease from here on and releases it when it ends.
            var backgroundLease = runLease;
            runLease = null;

            // Without the request's execution context: the run outlives the request, and must not see its HttpContext.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(() => RunInBackgroundAsync(scopeFactory, logger, run, id, dryRun, actor, clientAddress, backgroundLease));
            }

            return Result<RetentionRunDto>.Success(run.ToDto());
        }
        catch (Exception ex)
        {
            runLease?.Dispose();
            logger.LogError(ex, "An unexpected error occurred while starting retention policy {Id}.", id);
            return Result<RetentionRunDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public Result<RetentionRunDto> GetRun(string runId)
    {
        var run = runTracker.Get(runId);
        return run is null
            ? Result<RetentionRunDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionRunNotFound)
            : Result<RetentionRunDto>.Success(run.ToDto());
    }

    public Result<List<RetentionRunDto>> GetRuns() => Result<List<RetentionRunDto>>.Success(runTracker.List());

    private static async Task RunInBackgroundAsync(
        IServiceScopeFactory scopeFactory,
        ILogger logger,
        RetentionRun run,
        int policyId,
        bool dryRun,
        AuditActor actor,
        IPAddress? clientAddress,
        IDisposable? runLease)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var repository = scope.ServiceProvider.GetRequiredService<RetentionPolicyRepository>();
            var result = await repository.ExecutePolicy(policyId, dryRun, actor, clientAddress, runLease, run.ReportProgress);

            if (result.Status == RepositoryStatus.Success && result.Data is not null)
            {
                run.Complete(result.Data);
            }
            else
            {
                run.Fail(!string.IsNullOrEmpty(result.ResponseMessage) ? result.ResponseMessage : ResponseMessages.InternalServerError);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Retention run {RunId} of policy {Id} failed.", run.Id, policyId);
            run.Fail(ResponseMessages.InternalServerError);
        }
        finally
        {
            runLease?.Dispose();
        }
    }

    /// <summary>Runs a policy on behalf of <paramref name="actor"/>, who is recorded on every audit row and webhook.</summary>
    /// <param name="heldLease">The run gate lease, when the caller has taken it already; it is released at the end.</param>
    /// <param name="onProgress">Called with (repositories processed, repositories matched) as the run advances.</param>
    internal async Task<Result<RetentionExecutionResultDto>> ExecutePolicy(
        int id,
        bool dryRun,
        AuditActor actor,
        IPAddress? clientAddress,
        IDisposable? heldLease = null,
        Action<int, int>? onProgress = null)
    {
        // Dry runs only read, so they may overlap; live runs take the gate for their whole duration.
        using var runLease = dryRun ? null : heldLease ?? runGate.TryEnter();
        if (!dryRun && runLease is null)
        {
            return Result<RetentionExecutionResultDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.RetentionRunInProgress);
        }

        try
        {
            var policy = await context.RetentionPolicies.FindAsync(id);
            if (policy is null)
            {
                return Result<RetentionExecutionResultDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
            }

            var catalog = await registryRepository.GetCatalogForRetentionAsync();
            if (catalog.Status != RepositoryStatus.Success || catalog.Data is null)
            {
                return Result<RetentionExecutionResultDto>.Failure(
                    catalog.Status,
                    !string.IsNullOrEmpty(catalog.ResponseMessage)
                        ? catalog.ResponseMessage
                        : ResponseMessages.RegistryUpstreamError);
            }

            var matchingRepos = catalog.Data
                .Where(name => RepositoryPermissionRepository.PatternMatchesRepository(policy.RepositoryPattern, name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var protectedPatterns = ParseProtectedPatterns(policy.ProtectedTagPatterns);
            var executionResult = new RetentionExecutionResultDto
            {
                PolicyId = policy.Id,
                PolicyName = policy.Name,
                DryRun = dryRun,
                MatchedRepositoriesCount = matchingRepos.Count
            };

            var nowUtc = DateTime.UtcNow;
            var processedRepos = 0;

            foreach (var repo in matchingRepos)
            {
                onProgress?.Invoke(processedRepos++, matchingRepos.Count);
                var scan = await registryRepository.ScanRepositoryForRetentionAsync(repo);
                if (scan.ListingProblem is not null)
                {
                    executionResult.SkippedRepositoriesCount++;
                    executionResult.Items.Add(new RetentionTagActionDto
                    {
                        Repository = repo,
                        Action = ActionError,
                        Reason = $"{scan.ListingProblem}; repository skipped"
                    });
                    continue;
                }

                if (scan.Tags.Count == 0 && scan.UnreadableTags.Count == 0)
                {
                    continue;
                }

                var unreadableTags = scan.UnreadableTags;
                var tagSnapshots = scan.Tags
                    .Select(t => (t.Tag, t.Digest, t.CreatedAt, MatchedProtectedPattern: FindMatchingProtectedPattern(t.Tag, protectedPatterns)))
                    .ToList();

                // Fail closed: deleting a manifest removes every tag that points at it, so a tag we could not read
                // might be a protected or newest tag sharing a digest with a deletion candidate, or might itself be
                // misranked. Leave the whole repository alone until the registry answers for every tag.
                if (unreadableTags.Count > 0)
                {
                    executionResult.SkippedRepositoriesCount++;
                    foreach (var (tag, problem) in unreadableTags)
                    {
                        executionResult.Items.Add(new RetentionTagActionDto
                        {
                            Repository = repo,
                            Tag = tag,
                            Action = ActionError,
                            Reason = $"{problem}; nothing in this repository was deleted"
                        });
                    }

                    continue;
                }

                executionResult.EvaluatedTagsCount += tagSnapshots.Count;

                // Deleting is per image (digest): the registry removes every tag that points at it. So rules are
                // applied to images, and an image is kept whenever any of its tags must be kept.
                var images = tagSnapshots
                    .GroupBy(s => s.Digest, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new RetentionImage(
                        g.Key,
                        g.First().CreatedAt,
                        g.OrderBy(s => s.Tag, StringComparer.Ordinal).Select(s => (s.Tag, s.MatchedProtectedPattern)).ToList()))
                    .ToList();

                void Report(RetentionImage image, string tag, string action, string reason) =>
                    executionResult.Items.Add(new RetentionTagActionDto
                    {
                        Repository = repo,
                        Tag = tag,
                        Digest = image.Digest,
                        CreatedAt = image.CreatedAt,
                        Action = action,
                        Reason = reason
                    });

                // 1. Images carrying a protected tag are kept, together with their other tags.
                foreach (var image in images.Where(i => i.ProtectingTag is not null))
                {
                    foreach (var (tag, pattern) in image.Tags)
                    {
                        if (pattern is not null)
                        {
                            executionResult.ProtectedTagsCount++;
                            Report(image, tag, "Kept", $"Protected by pattern '{pattern}'");
                        }
                        else
                        {
                            executionResult.SkippedSharedDigestTagsCount++;
                            Report(image, tag, "SkippedSharedDigest", $"Same image as protected tag '{image.ProtectingTag}'");
                        }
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
                        Report(image, tag, "Kept", reason);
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

                    if (!expired)
                    {
                        foreach (var (tag, _) in image.Tags)
                        {
                            Report(image, tag, "Kept", reason);
                        }

                        continue;
                    }

                    if (!dryRun)
                    {
                        var delRes = await registryRepository.DeleteManifestForRetentionAsync(repo, image.Digest, actor, clientAddress);
                        if (delRes.Status != RepositoryStatus.Success)
                        {
                            executionResult.FailedDeletionsCount++;
                            foreach (var (tag, _) in image.Tags)
                            {
                                Report(image, tag, ActionError, $"{reason}, but the registry delete failed ({delRes.Status})");
                            }

                            continue;
                        }
                    }

                    executionResult.DeletedDigestsCount++;
                    foreach (var (tag, _) in image.Tags)
                    {
                        executionResult.DeletedTagsCount++;
                        Report(image, tag, dryRun ? "WouldDelete" : "Deleted", reason);
                    }
                }
            }

            onProgress?.Invoke(matchingRepos.Count, matchingRepos.Count);

            if (!dryRun)
            {
                policy.LastRunAt = nowUtc;
                policy.NextRunAt = ComputeNextRunAt(policy, nowUtc);
                policy.LastDeletedTagsCount = executionResult.DeletedTagsCount;
                policy.UpdatedAt = nowUtc;

                audit.Record(
                    AuditLogEnums.Description.Retention_Policy_Executed,
                    target: policy.Name,
                    repository: policy.RepositoryPattern,
                    actions: $"deleted:{executionResult.DeletedTagsCount}",
                    details: AuditService.Describe(
                        ("matchedRepositories", executionResult.MatchedRepositoriesCount),
                        ("deletedTags", executionResult.DeletedTagsCount),
                        ("deletedDigests", executionResult.DeletedDigestsCount),
                        ("skippedRepositories", executionResult.SkippedRepositoriesCount),
                        ("failedDeletions", executionResult.FailedDeletionsCount)),
                    actor: actor,
                    clientAddress: clientAddress);

                await context.SaveChangesAsync();

                webhookQueue.Enqueue(
                    "retention",
                    actor.Username,
                    policy.RepositoryPattern,
                    $"policy '{policy.Name}' deleted {executionResult.DeletedTagsCount} tag(s)");
            }

            return Result<RetentionExecutionResultDto>.Success(executionResult);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while executing retention policy {Id}.", id);
            return Result<RetentionExecutionResultDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    private sealed record RetentionImage(
        string Digest,
        DateTime? CreatedAt,
        List<(string Tag, string? MatchedProtectedPattern)> Tags)
    {
        public string? ProtectingTag => Tags.FirstOrDefault(t => t.MatchedProtectedPattern is not null).Tag;
    }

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

    private static string DescribePolicy(RetentionPolicy policy) => AuditService.Describe(
        ("keepLast", policy.KeepLastCount),
        ("maxAgeDays", policy.MaxAgeDays),
        ("protected", policy.ProtectedTagPatterns),
        ("intervalHours", policy.RunIntervalHours),
        ("enabled", policy.IsEnabled));

    private static string? ValidateDto(
        SaveRetentionPolicyDto dto,
        out string normalizedName,
        out string normalizedPattern,
        out string normalizedProtected)
    {
        normalizedName = dto.Name?.Trim() ?? string.Empty;
        normalizedPattern = dto.RepositoryPattern?.Trim().ToLowerInvariant() ?? string.Empty;
        var protectedPatterns = ParseProtectedPatterns(dto.ProtectedTagPatterns);
        normalizedProtected = string.Join(",", protectedPatterns);

        // A pattern that can never match a tag protects nothing, silently. Reject it instead.
        if (protectedPatterns.Any(p => !ProtectedTagPatternRegex.IsMatch(p)))
        {
            return ResponseMessages.InvalidProtectedTagPattern;
        }

        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        if (!RepositoryPermissionRepository.IsValidPattern(normalizedPattern))
        {
            return ResponseMessages.InvalidRepositoryPattern;
        }

        var hasKeepCount = dto.KeepLastCount.HasValue;
        var hasMaxAge = dto.MaxAgeDays.HasValue;

        if (!hasKeepCount && !hasMaxAge)
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        if (hasKeepCount && dto.KeepLastCount!.Value < 1)
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        if (hasMaxAge && dto.MaxAgeDays!.Value < 1)
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        if (dto.RunIntervalHours.HasValue && dto.RunIntervalHours.Value < 1)
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        return null;
    }

    /// <summary>A scheduled run that fails (registry down, for example) is retried after this delay.</summary>
    internal static readonly TimeSpan ScheduledRunRetryDelay = TimeSpan.FromMinutes(15);

    internal static DateTime? ComputeNextRunAt(RetentionPolicy policy, DateTime fromUtc)
        => policy.IsEnabled && policy.RunIntervalHours is >= 1
            ? fromUtc.AddHours(policy.RunIntervalHours.Value)
            : null;

    public async Task<int> ExecuteDueScheduledPoliciesAsync()
    {
        var nowUtc = DateTime.UtcNow;

        // A scheduled policy without a NextRunAt (written by an older version) gets one interval from now
        // instead of running immediately.
        var unscheduled = await context.RetentionPolicies
            .Where(p => p.IsEnabled && p.RunIntervalHours != null && p.RunIntervalHours >= 1 && p.NextRunAt == null)
            .ToListAsync();
        foreach (var policy in unscheduled)
        {
            policy.NextRunAt = ComputeNextRunAt(policy, nowUtc);
        }

        if (unscheduled.Count > 0)
        {
            await context.SaveChangesAsync();
        }

        var duePolicyIds = await context.RetentionPolicies
            .AsNoTracking()
            .Where(p => p.IsEnabled && p.RunIntervalHours != null && p.RunIntervalHours >= 1 && p.NextRunAt != null && p.NextRunAt <= nowUtc)
            .OrderBy(p => p.NextRunAt)
            .ThenBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync();

        if (duePolicyIds.Count == 0)
        {
            return 0;
        }

        var executedCount = 0;
        foreach (var policyId in duePolicyIds)
        {
            // Scheduled runs act as "system", not as whichever account happens to have the lowest id.
            var res = await ExecutePolicy(policyId, dryRun: false, ScheduledRunActor, clientAddress: null);
            if (res.Status == RepositoryStatus.Success)
            {
                executedCount++;
                continue;
            }

            // Another live run holds the gate: try again on the next tick. Any other failure backs off so an
            // unreachable registry is not polled every minute.
            if (res.Status != RepositoryStatus.Conflict)
            {
                var policy = await context.RetentionPolicies.FindAsync(policyId);
                if (policy is not null)
                {
                    policy.NextRunAt = DateTime.UtcNow.Add(ScheduledRunRetryDelay);
                    await context.SaveChangesAsync();
                    logger.LogWarning(
                        "Scheduled retention policy '{Policy}' failed ({Status}); retrying at {NextRunAt:u}.",
                        LogSanitizer.Clean(policy.Name), res.Status, policy.NextRunAt);
                }
            }
        }

        return executedCount;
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

    // OCI tag characters plus the * and ? wildcards, up to the 128-character tag limit.
    private static readonly Regex ProtectedTagPatternRegex = new(@"^[A-Za-z0-9_.\-*?]{1,128}$", RegexOptions.Compiled);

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

    private static RetentionPolicyDto MapToDto(RetentionPolicy p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        RepositoryPattern = p.RepositoryPattern,
        KeepLastCount = p.KeepLastCount,
        MaxAgeDays = p.MaxAgeDays,
        ProtectedTagPatterns = p.ProtectedTagPatterns,
        IsEnabled = p.IsEnabled,
        RunIntervalHours = p.RunIntervalHours,
        LastRunAt = p.LastRunAt,
        NextRunAt = p.NextRunAt,
        LastDeletedTagsCount = p.LastDeletedTagsCount,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt
    };

    private static readonly Expression<Func<RetentionPolicy, RetentionPolicyDto>> ToDto = p => new RetentionPolicyDto
    {
        Id = p.Id,
        Name = p.Name,
        RepositoryPattern = p.RepositoryPattern,
        KeepLastCount = p.KeepLastCount,
        MaxAgeDays = p.MaxAgeDays,
        ProtectedTagPatterns = p.ProtectedTagPatterns,
        IsEnabled = p.IsEnabled,
        RunIntervalHours = p.RunIntervalHours,
        LastRunAt = p.LastRunAt,
        NextRunAt = p.NextRunAt,
        LastDeletedTagsCount = p.LastDeletedTagsCount,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt
    };
}

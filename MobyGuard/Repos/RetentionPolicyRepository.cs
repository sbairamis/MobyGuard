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
    ILogger<RetentionPolicyRepository> logger,
    TimeProvider timeProvider)
{
    private const string ActionError = "Error";
    private const string ActionDeleted = "Deleted";

    /// <summary>Most repositories a retention notification names; it counts the others.</summary>
    internal const int NotifiedRepositoriesLimit = 10;

    public async Task<Result<List<RetentionPolicyDto>>> GetAll()
    {
        var policies = await context.RetentionPolicies
            .AsNoTracking()
            .OrderBy(p => p.Id)
            .Select(ToDto)
            .ToListAsync();

        return Result<List<RetentionPolicyDto>>.Success(policies);
    }

    public async Task<Result<RetentionPolicyDto>> GetById(int id)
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

    public async Task<Result<RetentionPolicyDto>> Add(SaveRetentionPolicyDto dto)
    {
        var validationError = ValidateDto(
            dto, out var normalizedName, out var normalizedPattern, out var normalizedProtected, out var normalizedCounted, out var normalizedUncounted);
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
            CountedTagPatterns = normalizedCounted,
            UncountedTagPatterns = normalizedUncounted,
            MaxAgeDays = dto.MaxAgeDays,
            ProtectedTagPatterns = normalizedProtected,
            IsEnabled = dto.IsEnabled,
            RunIntervalHours = dto.RunIntervalHours,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            UpdatedAt = timeProvider.GetUtcNow().UtcDateTime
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

    public async Task<Result> Update(int id, SaveRetentionPolicyDto dto)
    {
        var entity = await context.RetentionPolicies.FindAsync(id);
        if (entity is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RetentionPolicyNotFound);
        }

        var validationError = ValidateDto(
            dto, out var normalizedName, out var normalizedPattern, out var normalizedProtected, out var normalizedCounted, out var normalizedUncounted);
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
            ("countedTags", entity.CountedTagPatterns, normalizedCounted),
            ("uncountedTags", entity.UncountedTagPatterns, normalizedUncounted),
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
        entity.CountedTagPatterns = normalizedCounted;
        entity.UncountedTagPatterns = normalizedUncounted;
        entity.MaxAgeDays = dto.MaxAgeDays;
        entity.ProtectedTagPatterns = normalizedProtected;
        entity.IsEnabled = dto.IsEnabled;
        entity.RunIntervalHours = dto.RunIntervalHours;
        entity.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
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

    public async Task<Result> DeleteById(int id)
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
                .Where(name => RepositoryPatterns.PatternMatchesRepository(policy.RepositoryPattern, name))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var protectedPatterns = RetentionRules.ParseTagPatterns(policy.ProtectedTagPatterns);
            var executionResult = new RetentionExecutionResultDto
            {
                PolicyId = policy.Id,
                PolicyName = policy.Name,
                DryRun = dryRun,
                MatchedRepositoriesCount = matchingRepos.Count
            };

            var nowUtc = timeProvider.GetUtcNow().UtcDateTime;
            var processedRepos = 0;

            foreach (var repo in matchingRepos)
            {
                onProgress?.Invoke(processedRepos++, matchingRepos.Count);
                try
                {
                    await ApplyToRepositoryAsync(policy, repo, protectedPatterns, executionResult, nowUtc, actor, clientAddress);
                }
                catch (Exception ex)
                {
                    // One repository must not keep the policy from reaching the others.
                    logger.LogError(
                        ex,
                        "An unexpected error occurred while applying retention policy {Id} to {Repository}.",
                        id,
                        LogSanitizer.Clean(repo));
                    executionResult.SkippedRepositoriesCount++;
                    executionResult.Items.Add(new RetentionTagActionDto
                    {
                        Repository = repo,
                        Action = ActionError,
                        Reason = "An unexpected error occurred; the rest of this repository was skipped"
                    });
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

                if (DescribeRunForNotification(executionResult) is { } summary)
                {
                    webhookQueue.Enqueue("retention", actor.Username, policy.RepositoryPattern, summary);
                }
            }

            return Result<RetentionExecutionResultDto>.Success(executionResult);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while executing retention policy {Id}.", id);
            return Result<RetentionExecutionResultDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    /// <summary>
    /// Applies a policy to one repository: reads its tags, lets <see cref="RetentionRules.Decide"/> judge each image,
    /// and deletes the expired ones unless this is a dry run. Every tag's outcome is added to the result.
    /// </summary>
    private async Task ApplyToRepositoryAsync(
        RetentionPolicy policy,
        string repo,
        List<string> protectedPatterns,
        RetentionExecutionResultDto executionResult,
        DateTime nowUtc,
        AuditActor actor,
        IPAddress? clientAddress)
    {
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
            return;
        }

        if (scan.Tags.Count == 0 && scan.UnreadableTags.Count == 0)
        {
            return;
        }

        // Fail closed: deleting a manifest removes every tag that points at it, so a tag we could not read
        // might be a protected or newest tag sharing a digest with a deletion candidate, or might itself be
        // misranked. Leave the whole repository alone until the registry answers for every tag.
        if (scan.UnreadableTags.Count > 0)
        {
            executionResult.SkippedRepositoriesCount++;
            foreach (var (tag, problem) in scan.UnreadableTags)
            {
                executionResult.Items.Add(new RetentionTagActionDto
                {
                    Repository = repo,
                    Tag = tag,
                    Action = ActionError,
                    Reason = $"{problem}; nothing in this repository was deleted"
                });
            }

            return;
        }

        executionResult.EvaluatedTagsCount += scan.Tags.Count;

        var images = RetentionRules.GroupIntoImages(
            scan.Tags.Select(t => (t.Tag, t.Digest, t.CreatedAt, t.References)),
            protectedPatterns);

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

        foreach (var verdict in RetentionRules.Decide(policy, images, nowUtc))
        {
            var image = verdict.Image;
            switch (verdict.Outcome)
            {
                case RetentionOutcome.Protected:
                    executionResult.ProtectedTagsCount++;
                    Report(image, verdict.Tag!, "Kept", verdict.Reason);
                    break;

                case RetentionOutcome.SharedWithProtected:
                case RetentionOutcome.PartOfKeptImage:
                    executionResult.SkippedSharedDigestTagsCount++;
                    Report(image, verdict.Tag!, "SkippedSharedDigest", verdict.Reason);
                    break;

                case RetentionOutcome.Kept:
                    Report(image, verdict.Tag!, "Kept", verdict.Reason);
                    break;

                case RetentionOutcome.Expired:
                    if (!executionResult.DryRun)
                    {
                        var delRes = await registryRepository.DeleteManifestForRetentionAsync(repo, image.Digest, actor, clientAddress);
                        if (delRes.Status != RepositoryStatus.Success)
                        {
                            executionResult.FailedDeletionsCount++;
                            foreach (var (tag, _) in image.Tags)
                            {
                                Report(image, tag, ActionError, $"{verdict.Reason}, but the registry delete failed ({delRes.Status})");
                            }

                            break;
                        }
                    }

                    executionResult.DeletedDigestsCount++;
                    foreach (var (tag, _) in image.Tags)
                    {
                        executionResult.DeletedTagsCount++;
                        Report(image, tag, executionResult.DryRun ? "WouldDelete" : ActionDeleted, verdict.Reason);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The notification text for a live run: one message for the whole run, since the images it deletes are not
    /// notified one by one. Null when the run deleted nothing and nothing went wrong, so that a scheduled policy does
    /// not post "deleted 0 tags" every time it runs.
    /// </summary>
    internal static string? DescribeRunForNotification(RetentionExecutionResultDto result)
    {
        if (result.DeletedTagsCount == 0 && result.FailedDeletionsCount == 0 && result.SkippedRepositoriesCount == 0)
        {
            return null;
        }

        List<string> parts = [];
        if (result.DeletedTagsCount > 0)
        {
            var byRepository = result.Items
                .Where(i => i.Action == ActionDeleted)
                .GroupBy(i => i.Repository, StringComparer.Ordinal)
                .Select(g => (Repository: g.Key, Tags: g.Count()))
                .OrderByDescending(r => r.Tags)
                .ThenBy(r => r.Repository, StringComparer.Ordinal)
                .ToList();

            var named = string.Join(", ", byRepository.Take(NotifiedRepositoriesLimit).Select(r => $"{r.Repository} ({r.Tags})"));
            var others = byRepository.Count > NotifiedRepositoriesLimit
                ? $" and {byRepository.Count - NotifiedRepositoriesLimit} more"
                : string.Empty;

            parts.Add($"deleted {Count(result.DeletedTagsCount, "tag", "tags")} ({Count(result.DeletedDigestsCount, "image", "images")}) " +
                      $"in {Count(byRepository.Count, "repository", "repositories")}: {named}{others}");
        }

        if (result.FailedDeletionsCount > 0)
        {
            parts.Add($"{Count(result.FailedDeletionsCount, "deletion", "deletions")} failed");
        }

        if (result.SkippedRepositoriesCount > 0)
        {
            parts.Add($"{Count(result.SkippedRepositoriesCount, "repository", "repositories")} skipped because the registry could not be read");
        }

        return $"policy '{result.PolicyName}': {string.Join("; ", parts)}";

        static string Count(int n, string one, string many) => $"{n} {(n == 1 ? one : many)}";
    }

    private static string DescribePolicy(RetentionPolicy policy)
    {
        List<(string Field, object? Value)> fields = [("keepLast", policy.KeepLastCount)];

        // Only a policy that counts some tags says which; the others read as they always have.
        if (TagCounting.Of(policy).IsFiltered)
        {
            fields.Add(("countedTags", policy.CountedTagPatterns));
            fields.Add(("uncountedTags", policy.UncountedTagPatterns));
        }

        fields.AddRange([
            ("maxAgeDays", policy.MaxAgeDays),
            ("protected", policy.ProtectedTagPatterns),
            ("intervalHours", policy.RunIntervalHours),
            ("enabled", policy.IsEnabled)]);

        return AuditService.Describe([.. fields]);
    }

    private static string? ValidateDto(
        SaveRetentionPolicyDto dto,
        out string normalizedName,
        out string normalizedPattern,
        out string normalizedProtected,
        out string normalizedCounted,
        out string normalizedUncounted)
    {
        normalizedName = dto.Name?.Trim() ?? string.Empty;
        normalizedPattern = string.Empty;
        var protectedPatterns = RetentionRules.ParseTagPatterns(dto.ProtectedTagPatterns);
        normalizedProtected = string.Join(",", protectedPatterns);
        var countedPatterns = RetentionRules.ParseTagPatterns(dto.CountedTagPatterns);
        normalizedCounted = string.Join(",", countedPatterns);
        var uncountedPatterns = RetentionRules.ParseTagPatterns(dto.UncountedTagPatterns);
        normalizedUncounted = string.Join(",", uncountedPatterns);

        // A pattern that can never match a tag protects nothing, silently. Reject it instead.
        if (protectedPatterns.Any(p => !TagPatternRegex.IsMatch(p)))
        {
            return ResponseMessages.InvalidProtectedTagPattern;
        }

        if (countedPatterns.Concat(uncountedPatterns).Any(p => !TagPatternRegex.IsMatch(p)))
        {
            return ResponseMessages.InvalidCountedTagPattern;
        }

        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            return ResponseMessages.InvalidRetentionPolicyRule;
        }

        // One pattern or several separated by commas, stored sorted and comma-joined like access policies.
        if (!RepositoryPatterns.TryNormalizeRepositoryPatterns(dto.RepositoryPattern, null, out _, out normalizedPattern))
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

        // Which tags count only changes what Keep Last keeps; without Keep Last it would quietly do nothing.
        if (!hasKeepCount && (countedPatterns.Count > 0 || uncountedPatterns.Count > 0))
        {
            return ResponseMessages.TagCountingNeedsKeepLast;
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
        var nowUtc = timeProvider.GetUtcNow().UtcDateTime;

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
                    policy.NextRunAt = timeProvider.GetUtcNow().UtcDateTime.Add(ScheduledRunRetryDelay);
                    await context.SaveChangesAsync();
                    logger.LogWarning(
                        "Scheduled retention policy '{Policy}' failed ({Status}); retrying at {NextRunAt:u}.",
                        LogSanitizer.Clean(policy.Name), res.Status, policy.NextRunAt);
                }
            }
        }

        return executedCount;
    }

    // OCI tag characters plus the * and ? wildcards, up to the 128-character tag limit.
    private static readonly Regex TagPatternRegex = new(@"^[A-Za-z0-9_.\-*?]{1,128}$", RegexOptions.Compiled);

    private static RetentionPolicyDto MapToDto(RetentionPolicy p) => new()
    {
        Id = p.Id,
        Name = p.Name,
        RepositoryPattern = p.RepositoryPattern,
        KeepLastCount = p.KeepLastCount,
        CountedTagPatterns = p.CountedTagPatterns,
        UncountedTagPatterns = p.UncountedTagPatterns,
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
        CountedTagPatterns = p.CountedTagPatterns,
        UncountedTagPatterns = p.UncountedTagPatterns,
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

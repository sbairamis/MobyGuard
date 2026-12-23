using Microsoft.EntityFrameworkCore;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.WebhookSubscriptionDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;
using MobyGuard.Services;

namespace MobyGuard.Repos;

public class WebhookSubscriptionRepository(
    DatabaseContext context,
    OutboundWebhookDispatcher dispatcher,
    AuditService audit,
    TimeProvider timeProvider)
{
    private static readonly string[] SupportedProviders =
    [
        OutboundWebhookDispatcher.ProviderSlack,
        OutboundWebhookDispatcher.ProviderDiscord,
        OutboundWebhookDispatcher.ProviderTeams
    ];

    public async Task<Result<List<WebhookSubscriptionDto>>> GetAll()
    {
        var entities = await context.WebhookSubscriptions
            .AsNoTracking()
            .OrderBy(w => w.Id)
            .ToListAsync();

        var items = entities.Select(MapToDto).ToList();

        return Result<List<WebhookSubscriptionDto>>.Success(items);
    }

    public async Task<Result<WebhookSubscriptionDto>> GetById(int id)
    {
        var entity = await context.WebhookSubscriptions
            .AsNoTracking()
            .FirstOrDefaultAsync(w => w.Id == id);

        if (entity is null)
        {
            return Result<WebhookSubscriptionDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.WebhookSubscriptionNotFound);
        }

        return Result<WebhookSubscriptionDto>.Success(MapToDto(entity));
    }

    public async Task<Result<WebhookSubscriptionDto>> Add(SaveWebhookSubscriptionDto dto)
    {
        var error = ValidateDto(dto, requireTargetUrl: true, out var normalizedName, out var normalizedProvider, out var normalizedUrl, out var normalizedPattern);
        if (error is not null)
        {
            return Result<WebhookSubscriptionDto>.Failure(RepositoryStatus.BadRequest, error);
        }

        if (await context.WebhookSubscriptions.AnyAsync(w => w.Name == normalizedName))
        {
            return Result<WebhookSubscriptionDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.WebhookSubscriptionExists);
        }

        var entity = new WebhookSubscription
        {
            Name = normalizedName,
            Provider = normalizedProvider,
            TargetUrl = normalizedUrl,
            RepositoryPattern = normalizedPattern,
            NotifyOnPush = dto.NotifyOnPush,
            NotifyOnDelete = dto.NotifyOnDelete,
            NotifyOnRetention = dto.NotifyOnRetention,
            IsEnabled = dto.IsEnabled,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
            UpdatedAt = timeProvider.GetUtcNow().UtcDateTime
        };

        context.WebhookSubscriptions.Add(entity);

        audit.Record(
            AuditLogEnums.Description.Webhook_Created,
            target: entity.Name,
            repository: entity.RepositoryPattern,
            actions: FormatEvents(entity.NotifyOnPush, entity.NotifyOnDelete, entity.NotifyOnRetention),
            details: AuditService.Describe(
                ("provider", entity.Provider),
                ("host", GetHost(entity.TargetUrl)),
                ("enabled", entity.IsEnabled)));

        await context.SaveChangesAsync();

        return Result<WebhookSubscriptionDto>.Success(MapToDto(entity));
    }

    public async Task<Result> Update(int id, SaveWebhookSubscriptionDto dto)
    {
        var entity = await context.WebhookSubscriptions.FindAsync(id);
        if (entity is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.WebhookSubscriptionNotFound);
        }

        var error = ValidateDto(dto, requireTargetUrl: false, out var normalizedName, out var normalizedProvider, out var normalizedUrl, out var normalizedPattern);
        if (error is not null)
        {
            return Result.Failure(RepositoryStatus.BadRequest, error);
        }

        var effectiveUrl = string.IsNullOrEmpty(normalizedUrl) ? entity.TargetUrl : normalizedUrl;

        if (await context.WebhookSubscriptions.AnyAsync(w => w.Id != id && w.Name == normalizedName))
        {
            return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.WebhookSubscriptionExists);
        }

        var changeDetails = AuditService.Diff(
            ("name", entity.Name, normalizedName),
            ("provider", entity.Provider, normalizedProvider),
            ("host", GetHost(entity.TargetUrl), GetHost(effectiveUrl)),
            ("pattern", entity.RepositoryPattern, normalizedPattern),
            ("events",
                FormatEvents(entity.NotifyOnPush, entity.NotifyOnDelete, entity.NotifyOnRetention),
                FormatEvents(dto.NotifyOnPush, dto.NotifyOnDelete, dto.NotifyOnRetention)),
            ("enabled", entity.IsEnabled, dto.IsEnabled));

        // The full URL is a credential, so only record that it changed (e.g. token rotation on the same host).
        if (!string.Equals(entity.TargetUrl, effectiveUrl, StringComparison.Ordinal)
            && string.Equals(GetHost(entity.TargetUrl), GetHost(effectiveUrl), StringComparison.OrdinalIgnoreCase))
        {
            changeDetails = string.IsNullOrEmpty(changeDetails) ? "url: changed" : $"{changeDetails}; url: changed";
        }

        entity.Name = normalizedName;
        entity.Provider = normalizedProvider;
        entity.TargetUrl = effectiveUrl;
        entity.RepositoryPattern = normalizedPattern;
        entity.NotifyOnPush = dto.NotifyOnPush;
        entity.NotifyOnDelete = dto.NotifyOnDelete;
        entity.NotifyOnRetention = dto.NotifyOnRetention;
        entity.IsEnabled = dto.IsEnabled;
        entity.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;

        if (changeDetails.Length > 0)
        {
            audit.Record(
                AuditLogEnums.Description.Webhook_Updated,
                target: entity.Name,
                repository: entity.RepositoryPattern,
                actions: FormatEvents(entity.NotifyOnPush, entity.NotifyOnDelete, entity.NotifyOnRetention),
                details: changeDetails);
        }

        await context.SaveChangesAsync();

        return Result.Success();
    }

    public async Task<Result> DeleteById(int id)
    {
        var entity = await context.WebhookSubscriptions.FindAsync(id);
        if (entity is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.WebhookSubscriptionNotFound);
        }

        context.WebhookSubscriptions.Remove(entity);

        audit.Record(
            AuditLogEnums.Description.Webhook_Deleted,
            target: entity.Name,
            repository: entity.RepositoryPattern,
            actions: FormatEvents(entity.NotifyOnPush, entity.NotifyOnDelete, entity.NotifyOnRetention),
            details: AuditService.Describe(
                ("provider", entity.Provider),
                ("host", GetHost(entity.TargetUrl))));

        await context.SaveChangesAsync();

        return Result.Success();
    }

    public async Task<Result<WebhookDeliveryResultDto>> TestSubscription(int id, int callerId)
    {
        var entity = await context.WebhookSubscriptions.FindAsync(id);
        if (entity is null)
        {
            return Result<WebhookDeliveryResultDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.WebhookSubscriptionNotFound);
        }

        var caller = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == callerId);
        var actorName = caller?.Username ?? "admin";

        var delivery = await dispatcher.SendSingleAsync(
            entity,
            title: "MobyGuard: Test Notification",
            summary: $"Test notification triggered by `{actorName}` for webhook `{entity.Name}` ({entity.Provider}).",
            actor: actorName,
            repositoryScope: entity.RepositoryPattern,
            eventType: "Webhook_Test");

        audit.Record(
            AuditLogEnums.Description.Webhook_Tested,
            target: entity.Name,
            details: AuditService.Describe(
                ("provider", entity.Provider),
                ("host", GetHost(entity.TargetUrl)),
                ("statusCode", delivery.StatusCode),
                ("success", delivery.Success)));

        await context.SaveChangesAsync();

        return Result<WebhookDeliveryResultDto>.Success(delivery);
    }

    private static string GetHost(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : "—";

    private static string FormatEvents(bool push, bool delete, bool retention)
    {
        var events = new List<string>(3);
        if (push) events.Add("push");
        if (delete) events.Add("delete");
        if (retention) events.Add("retention");
        return string.Join(",", events);
    }

    private static string? ValidateDto(
        SaveWebhookSubscriptionDto dto,
        bool requireTargetUrl,
        out string normalizedName,
        out string normalizedProvider,
        out string normalizedUrl,
        out string normalizedPattern)
    {
        normalizedName = dto.Name?.Trim() ?? string.Empty;
        normalizedUrl = dto.TargetUrl?.Trim() ?? string.Empty;
        normalizedPattern = string.Empty;

        var matchedProvider = SupportedProviders.FirstOrDefault(p =>
            string.Equals(p, dto.Provider?.Trim(), StringComparison.OrdinalIgnoreCase));
        normalizedProvider = matchedProvider ?? string.Empty;

        if (string.IsNullOrWhiteSpace(normalizedName) || string.IsNullOrEmpty(normalizedProvider))
        {
            return ResponseMessages.InvalidWebhookSubscription;
        }

        if (requireTargetUrl || !string.IsNullOrEmpty(normalizedUrl))
        {
            if (!WebhookUrlValidator.IsValidPublicWebhookUrl(normalizedUrl, out _))
            {
                return ResponseMessages.InvalidWebhookSubscription;
            }
        }

        // One pattern or several separated by commas, stored sorted and comma-joined like access policies.
        if (!RepositoryPatterns.TryNormalizeRepositoryPatterns(dto.RepositoryPattern, null, out _, out normalizedPattern))
        {
            return ResponseMessages.InvalidRepositoryPattern;
        }

        if (!dto.NotifyOnPush && !dto.NotifyOnDelete && !dto.NotifyOnRetention)
        {
            return ResponseMessages.InvalidWebhookSubscription;
        }

        return null;
    }

    private static WebhookSubscriptionDto MapToDto(WebhookSubscription w) => new()
    {
        Id = w.Id,
        Name = w.Name,
        Provider = w.Provider,
        TargetUrl = WebhookUrlValidator.MaskTargetUrl(w.TargetUrl),
        RepositoryPattern = w.RepositoryPattern,
        NotifyOnPush = w.NotifyOnPush,
        NotifyOnDelete = w.NotifyOnDelete,
        NotifyOnRetention = w.NotifyOnRetention,
        IsEnabled = w.IsEnabled,
        LastTriggeredAt = w.LastTriggeredAt,
        LastStatusCode = w.LastStatusCode,
        CreatedAt = w.CreatedAt,
        UpdatedAt = w.UpdatedAt
    };
}

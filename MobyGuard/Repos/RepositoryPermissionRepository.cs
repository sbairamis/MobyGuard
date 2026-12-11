using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RepositoryPermissionDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Pagination;
using MobyGuard.Services;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public partial class RepositoryPermissionRepository(
    DatabaseContext context,
    AuditService audit,
    ILogger<RepositoryPermissionRepository> logger)
{
    // Matches "*", "<namespace>/*", or valid Docker repository names ("team-a/app", "library/nginx", "my-app").
    [GeneratedRegex(@"^(\*|[a-z0-9]+([._-][a-z0-9]+)*(\/[a-z0-9]+([._-][a-z0-9]+)*)*(\/\*)?)$", RegexOptions.Compiled)]
    private static partial Regex RepositoryPatternRegex();

    // OCI Distribution Spec repository name: lowercase alphanumeric segments separated by "/", max 255 chars.
    [GeneratedRegex(@"^[a-z0-9]+(?:(?:[._]|__|[-]+)[a-z0-9]+)*(?:/[a-z0-9]+(?:(?:[._]|__|[-]+)[a-z0-9]+)*)*$", RegexOptions.Compiled)]
    private static partial Regex RepositoryNameRegex();

    // Matches prefix username wildcards such as "rpi-*", "lp_*", or "site01.*".
    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{0,62}\*$", RegexOptions.Compiled)]
    private static partial Regex UsernamePatternRegex();

    public async Task<Result<PagedResponse<List<RepositoryPermissionDto>>>> GetAllPaged(
        RepositoryPermissionQueryFilterDto filter)
    {
        try
        {
            var validFilter = new PaginationFilter(filter.PageNumber, filter.PageSize);

            var query = context.RepositoryPermissions
                .AsNoTracking()
                .Include(p => p.User)
                .AsQueryable();

            if (filter.UserId.HasValue)
            {
                query = query.Where(p => p.UserId == filter.UserId.Value);
            }

            if (!string.IsNullOrWhiteSpace(filter.Username))
            {
                var normalizedUsername = filter.Username.Trim().ToLowerInvariant();
                query = query.Where(p =>
                    (p.User != null && p.User.Username.ToLower().Contains(normalizedUsername))
                    || (p.UsernamePattern != null && p.UsernamePattern.ToLower().Contains(normalizedUsername)));
            }

            if (!string.IsNullOrWhiteSpace(filter.RepositoryPattern))
            {
                var normalizedPattern = filter.RepositoryPattern.Trim().ToLowerInvariant();
                query = query.Where(p => p.RepositoryPattern.ToLower().Contains(normalizedPattern));
            }

            var totalRecords = await query.CountAsync();

            var entities = await query
                .OrderBy(p => p.Id)
                .Skip((validFilter.PageNumber - 1) * validFilter.PageSize)
                .Take(validFilter.PageSize)
                .ToListAsync();

            var results = entities.Select(MapToDto).ToList();

            var pagedResponse = PaginationHelper.CreatePagedResponse(results, validFilter, totalRecords);

            return Result<PagedResponse<List<RepositoryPermissionDto>>>.Success(pagedResponse);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while fetching page {PageNumber} of repository permissions.", filter.PageNumber);

            return Result<PagedResponse<List<RepositoryPermissionDto>>>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<RepositoryPermissionDto>> GetById(uint id)
    {
        try
        {
            var entity = await context.RepositoryPermissions
                .AsNoTracking()
                .Include(p => p.User)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (entity is null)
            {
                return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.RepositoryPermissionNotFound);
            }

            return Result<RepositoryPermissionDto>.Success(MapToDto(entity));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while fetching repository permission with id: {Id}", id);

            return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<List<RepositoryPermissionDto>>> GetByUserId(int userId)
    {
        try
        {
            var user = await context.Users
                .AsNoTracking()
                .FirstOrDefaultAsync(u => u.Id == userId);

            if (user is null)
            {
                return Result<List<RepositoryPermissionDto>>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            var effective = await GetEffectivePermissionsForUserAsync(context, user.Id, user.Username, includeUser: true);

            var permissions = effective
                .OrderBy(p => p.RepositoryPattern, StringComparer.OrdinalIgnoreCase)
                .Select(MapToDto)
                .ToList();

            return Result<List<RepositoryPermissionDto>>.Success(permissions);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while fetching repository permissions for user {UserId}", userId);

            return Result<List<RepositoryPermissionDto>>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result<RepositoryPermissionDto>> Add(AddRepositoryPermissionDto dto)
    {
        try
        {
            if (!TryNormalizeRepositoryPatterns(dto.RepositoryPattern, dto.RepositoryPatterns, out var normalizedPatterns, out var canonicalPattern))
            {
                return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryPattern);
            }

            if (!dto.CanPull && !dto.CanPush && !dto.CanDelete)
            {
                return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.NoPermissionActionsSelected);
            }

            var hasUserId = dto.UserId.HasValue && dto.UserId.Value > 0;
            var trimmedUsernamePattern = dto.UsernamePattern?.Trim();
            var hasUsernamePattern = !string.IsNullOrEmpty(trimmedUsernamePattern);

            if (hasUserId == hasUsernamePattern)
            {
                return Result<RepositoryPermissionDto>.Failure(
                    RepositoryStatus.BadRequest,
                    hasUsernamePattern ? ResponseMessages.InvalidUsernamePattern : ResponseMessages.UserNotFound);
            }

            User? user = null;
            string? normalizedUsernamePattern = null;

            if (hasUserId)
            {
                user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == dto.UserId!.Value);
                if (user is null)
                {
                    return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.UserNotFound);
                }

                if (await context.RepositoryPermissions.AnyAsync(p => p.UserId == user.Id && p.RepositoryPattern == canonicalPattern))
                {
                    return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.RepositoryPermissionExists);
                }
            }
            else
            {
                normalizedUsernamePattern = trimmedUsernamePattern!.ToLowerInvariant();
                if (!IsValidUsernamePattern(normalizedUsernamePattern))
                {
                    return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUsernamePattern);
                }

                if (await context.RepositoryPermissions.AnyAsync(p => p.UsernamePattern == normalizedUsernamePattern && p.RepositoryPattern == canonicalPattern))
                {
                    return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.RepositoryPermissionExists);
                }
            }

            var now = DateTime.UtcNow;
            var entity = new RepositoryPermission
            {
                UserId = user?.Id,
                UsernamePattern = normalizedUsernamePattern,
                RepositoryPattern = canonicalPattern,
                CanPull = dto.CanPull,
                CanPush = dto.CanPush,
                CanDelete = dto.CanDelete,
                CreatedAt = now,
                UpdatedAt = now
            };

            context.RepositoryPermissions.Add(entity);

            var targetLabel = user?.Username ?? normalizedUsernamePattern!;

            audit.Record(
                AuditLogEnums.Description.Permission_Created,
                target: targetLabel,
                targetUserId: user?.Id,
                repository: canonicalPattern,
                actions: FormatActions(dto.CanPull, dto.CanPush, dto.CanDelete));

            await context.SaveChangesAsync();

            return Result<RepositoryPermissionDto>.Success(new RepositoryPermissionDto
            {
                Id = entity.Id,
                UserId = entity.UserId,
                Username = targetLabel,
                UsernamePattern = entity.UsernamePattern,
                IsWildcardUser = !string.IsNullOrEmpty(entity.UsernamePattern),
                RepositoryPattern = entity.RepositoryPattern,
                RepositoryPatterns = normalizedPatterns,
                CanPull = entity.CanPull,
                CanPush = entity.CanPush,
                CanDelete = entity.CanDelete,
                CreatedAt = entity.CreatedAt,
                UpdatedAt = entity.UpdatedAt
            });
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "An unexpected error occurred while adding repository permission for target {UserId}/{UsernamePattern}",
                dto.UserId,
                LogSanitizer.Clean(dto.UsernamePattern));

            return Result<RepositoryPermissionDto>.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result> Update(uint id, UpdateRepositoryPermissionDto dto)
    {
        try
        {
            var entity = await context.RepositoryPermissions
                .Include(p => p.User)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (entity is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RepositoryPermissionNotFound);
            }

            if (!TryNormalizeRepositoryPatterns(dto.RepositoryPattern, dto.RepositoryPatterns, out _, out var canonicalPattern))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryPattern);
            }

            if (!dto.CanPull && !dto.CanPush && !dto.CanDelete)
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.NoPermissionActionsSelected);
            }

            if (!string.Equals(entity.RepositoryPattern, canonicalPattern, StringComparison.OrdinalIgnoreCase))
            {
                var duplicateExists = entity.UserId.HasValue
                    ? await context.RepositoryPermissions.AnyAsync(p => p.Id != id && p.UserId == entity.UserId && p.RepositoryPattern == canonicalPattern)
                    : await context.RepositoryPermissions.AnyAsync(p => p.Id != id && p.UsernamePattern == entity.UsernamePattern && p.RepositoryPattern == canonicalPattern);

                if (duplicateExists)
                {
                    return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.RepositoryPermissionExists);
                }
            }

            var changeDetails = AuditService.Diff(
                ("pattern", entity.RepositoryPattern, canonicalPattern),
                ("actions",
                    FormatActions(entity.CanPull, entity.CanPush, entity.CanDelete),
                    FormatActions(dto.CanPull, dto.CanPush, dto.CanDelete)));

            entity.RepositoryPattern = canonicalPattern;
            entity.CanPull = dto.CanPull;
            entity.CanPush = dto.CanPush;
            entity.CanDelete = dto.CanDelete;
            entity.UpdatedAt = DateTime.UtcNow;

            audit.Record(
                AuditLogEnums.Description.Permission_Updated,
                target: entity.User?.Username ?? entity.UsernamePattern,
                targetUserId: entity.UserId,
                repository: canonicalPattern,
                actions: FormatActions(dto.CanPull, dto.CanPush, dto.CanDelete),
                details: changeDetails);

            await context.SaveChangesAsync();

            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while updating repository permission with id: {Id}", id);

            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public async Task<Result> DeleteById(uint id)
    {
        try
        {
            var entity = await context.RepositoryPermissions
                .Include(p => p.User)
                .FirstOrDefaultAsync(p => p.Id == id);

            if (entity is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.RepositoryPermissionNotFound);
            }

            context.RepositoryPermissions.Remove(entity);

            audit.Record(
                AuditLogEnums.Description.Permission_Deleted,
                target: entity.User?.Username ?? entity.UsernamePattern,
                targetUserId: entity.UserId,
                repository: entity.RepositoryPattern,
                actions: FormatActions(entity.CanPull, entity.CanPush, entity.CanDelete));

            await context.SaveChangesAsync();

            return Result.Success();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "An unexpected error occurred while deleting repository permission with id: {Id}", id);

            return Result.Failure(RepositoryStatus.InternalServerError, ResponseMessages.InternalServerError);
        }
    }

    public static async Task<List<RepositoryPermission>> GetEffectivePermissionsForUserAsync(
        DatabaseContext db,
        int userId,
        string username,
        bool includeUser = false)
    {
        var query = db.RepositoryPermissions.AsNoTracking();
        if (includeUser)
        {
            query = query.Include(p => p.User);
        }

        var candidates = await query
            .Where(p => p.UserId == userId || p.UsernamePattern != null)
            .ToListAsync();

        return candidates
            .Where(p => p.UserId == userId
                        || (!string.IsNullOrEmpty(p.UsernamePattern) && MatchesUsernamePattern(p.UsernamePattern, username)))
            .ToList();
    }

    public static bool IsValidPattern(string pattern)
        => !string.IsNullOrWhiteSpace(pattern) && RepositoryPatternRegex().IsMatch(pattern);

    public static bool IsValidRepositoryName(string? repositoryName)
        => !string.IsNullOrWhiteSpace(repositoryName)
           && repositoryName.Length <= 255
           && RepositoryNameRegex().IsMatch(repositoryName);

    public static bool IsValidUsernamePattern(string? usernamePattern)
        => !string.IsNullOrWhiteSpace(usernamePattern)
           && UsernamePatternRegex().IsMatch(usernamePattern);

    public static bool MatchesUsernamePattern(string pattern, string username)
    {
        if (string.IsNullOrWhiteSpace(pattern) || string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        if (pattern.EndsWith('*'))
        {
            var prefix = pattern[..^1];
            return prefix.Length > 0 && username.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(pattern, username, StringComparison.OrdinalIgnoreCase);
    }

    public static List<string> SplitPatterns(string? rawPatterns)
    {
        if (string.IsNullOrWhiteSpace(rawPatterns))
        {
            return [];
        }

        return rawPatterns
            .Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool TryNormalizeRepositoryPatterns(
        string? singleOrDelimited,
        List<string>? patternList,
        out List<string> normalizedPatterns,
        out string canonicalPattern)
    {
        normalizedPatterns = [];
        canonicalPattern = string.Empty;

        var rawItems = new List<string>();

        if (!string.IsNullOrWhiteSpace(singleOrDelimited))
        {
            rawItems.AddRange(singleOrDelimited.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        if (patternList is not null)
        {
            foreach (var item in patternList)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    rawItems.AddRange(item.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }
        }

        if (rawItems.Count == 0)
        {
            return false;
        }

        var distinct = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in rawItems)
        {
            var normalized = raw.Trim().ToLowerInvariant();
            if (!IsValidPattern(normalized))
            {
                return false;
            }

            distinct.Add(normalized);
        }

        normalizedPatterns = distinct.OrderBy(p => p, StringComparer.Ordinal).ToList();
        canonicalPattern = string.Join(",", normalizedPatterns);
        return true;
    }

    public static bool PatternMatchesRepository(string policyPatterns, string repositoryName)
    {
        foreach (var pattern in SplitPatterns(policyPatterns))
        {
            if (SinglePatternMatchesRepository(pattern, repositoryName))
            {
                return true;
            }
        }

        return false;
    }

    private static bool SinglePatternMatchesRepository(string pattern, string repositoryName)
    {
        if (!IsValidPattern(pattern) || (!IsValidRepositoryName(repositoryName) && !IsValidPattern(repositoryName)))
        {
            return false;
        }

        if (pattern == "*")
        {
            return true;
        }

        if (pattern.EndsWith("/*", StringComparison.Ordinal))
        {
            var prefix = pattern[..^1]; // Keep trailing '/' (e.g. "team-a/")
            return repositoryName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(pattern, repositoryName, StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatActions(bool canPull, bool canPush, bool canDelete)
    {
        var list = new List<string>(3);
        if (canPull) list.Add("pull");
        if (canPush) list.Add("push");
        if (canDelete) list.Add("delete");
        return string.Join(",", list);
    }

    private static RepositoryPermissionDto MapToDto(RepositoryPermission p) => new()
    {
        Id = p.Id,
        UserId = p.UserId,
        Username = p.User?.Username ?? p.UsernamePattern ?? string.Empty,
        UsernamePattern = p.UsernamePattern,
        IsWildcardUser = !string.IsNullOrEmpty(p.UsernamePattern),
        RepositoryPattern = p.RepositoryPattern,
        RepositoryPatterns = SplitPatterns(p.RepositoryPattern),
        CanPull = p.CanPull,
        CanPush = p.CanPush,
        CanDelete = p.CanDelete,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt
    };
}

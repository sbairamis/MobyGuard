using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MobyGuard.Classes;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.AuditLogDtos;
using MobyGuard.Database.Models;
using MobyGuard.Pagination;
using MobyGuard.Services;

using static MobyGuard.Enumerators.AuditLogEnums;
using static MobyGuard.Helpers.EnumsHelper;

namespace MobyGuard.Repos;

public class AuditLogRepository(
    DatabaseContext context,
    TimeProvider timeProvider,
    IOptions<AuditLogOptions> options,
    AuditService audit)
{
    public Task<Result<AuditLogSearchFiltersDto>> GetSearchFilters()
    {
        var filters = new AuditLogSearchFiltersDto
        {
            SearchBy = EnumToDictionary<SearchBy>(),
            ValuesStr = new AuditLogStringFiltersDto
            {
                Description = EnumToDictionary<Description>()
            }
        };

        return Task.FromResult(Result<AuditLogSearchFiltersDto>.Success(filters));
    }

    public async Task<Result<PagedResponse<List<AuditLog>>>> Search(LogsSearchRequestDto logsSearchRequestDto, PaginationFilter filter)
    {
        var validFilter = new PaginationFilter(filter.PageNumber, filter.PageSize);

        var baseQuery = GenerateWhereClause(logsSearchRequestDto);

        var totalRecords = await baseQuery.CountAsync();

        var results = await baseQuery
            .OrderByDescending(auditLog => auditLog.Id)
            .Skip((validFilter.PageNumber - 1) * validFilter.PageSize)
            .Take(validFilter.PageSize)
            .ToListAsync();

        var pagedResponse = PaginationHelper.CreatePagedResponse(results, validFilter, totalRecords);

        return Result<PagedResponse<List<AuditLog>>>.Success(pagedResponse);
    }

    private IQueryable<AuditLog> GenerateWhereClause(LogsSearchRequestDto logsSearchRequestDto)
    {
        var value = (logsSearchRequestDto.ValueStr ?? string.Empty).Trim().ToLowerInvariant();

        var baseQuery = context.AuditLogs.AsNoTracking();

        if (logsSearchRequestDto.SearchBy == SearchBy.UserId)
        {
            return int.TryParse(value, out var userId)
                ? baseQuery.Where(a => a.ActorUserId == userId || a.TargetUserId == userId)
                : baseQuery.Where(_ => false);
        }

        return logsSearchRequestDto.SearchBy switch
        {
            SearchBy.Username    => baseQuery.Where(a => a.Username.ToLower().Contains(value)),
            SearchBy.Repository  => baseQuery.Where(a => a.Repository.ToLower().Contains(value)),
            SearchBy.Actions     => baseQuery.Where(a => a.Actions.ToLower().Contains(value)),
            SearchBy.Description => baseQuery.Where(a => a.Description.ToLower().Contains(value)),
            SearchBy.ClientIp    => baseQuery.Where(a => a.ClientIp.ToLower().Contains(value)),
            SearchBy.Timestamp   => baseQuery.Where(a => a.CreatedAt >= logsSearchRequestDto.FromDate && a.CreatedAt <= logsSearchRequestDto.ToDate),
            SearchBy.Target      => baseQuery.Where(a => a.Target.ToLower().Contains(value)),
            SearchBy.Details     => baseQuery.Where(a => a.Details.ToLower().Contains(value)),
            _                    => baseQuery
        };
    }

    /// <summary>
    /// The entries a search matches, newest first, for a CSV export. The export itself is recorded first, with the
    /// search and the number of entries, so the copy shows in the log it was taken from.
    /// </summary>
    public async Task<IAsyncEnumerable<AuditLog>> ExportAsync(LogsSearchRequestDto logsSearchRequestDto, CancellationToken cancellationToken = default)
    {
        var query = GenerateWhereClause(logsSearchRequestDto);
        var count = await query.CountAsync(cancellationToken);

        var searched = logsSearchRequestDto.SearchBy != SearchBy.None;
        audit.Record(
            Description.Audit_Log_Exported,
            details: AuditService.Describe(
                ("search", searched ? logsSearchRequestDto.SearchBy.ToString() : "none"),
                ("value", searched ? logsSearchRequestDto.ValueStr?.Trim() ?? string.Empty : string.Empty),
                ("entries", count)));
        await context.SaveChangesAsync(cancellationToken);

        return query.OrderByDescending(auditLog => auditLog.Id).AsAsyncEnumerable();
    }

    public async Task<int> PurgeExpiredLogsAsync(CancellationToken cancellationToken = default)
    {
        var retentionDays = options.Value.RetentionDays;
        if (retentionDays == 0)
        {
            return 0;
        }

        var retentionCutoff = timeProvider.GetUtcNow().UtcDateTime.AddDays(-retentionDays);

        return await context.AuditLogs
            .Where(log => log.CreatedAt < retentionCutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }
}

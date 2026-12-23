using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MobyGuard.Auth;
using MobyGuard.Database.Dtos.AuditLogDtos;
using MobyGuard.Database.Models;
using MobyGuard.Helpers;
using MobyGuard.Pagination;
using MobyGuard.Repos;

namespace MobyGuard.Controllers;

[Authorize]
public class AuditLogController(AuditLogRepository repository, TimeProvider timeProvider) : CustomBaseController
{
    [HttpGet("filters")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(typeof(AuditLogSearchFiltersDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<AuditLogSearchFiltersDto>> GetSearchFilters()
    {
        var result = await repository.GetSearchFilters();

        return HandleResult(result);
    }

    [HttpGet]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(typeof(PagedResponse<List<AuditLog>>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<PagedResponse<List<AuditLog>>>> Search(
        [FromQuery] LogsSearchRequestDto logsSearchRequestDto,
        [FromQuery] PaginationFilter filter)
    {
        var result = await repository.Search(logsSearchRequestDto, filter);

        return HandleResult(result);
    }

    /// <summary>Every entry the search matches, newest first, as a CSV file. Streamed, so its size does not matter.</summary>
    [HttpGet("export")]
    [Authorize(Roles = Roles.Admin)]
    [Produces("text/csv")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    public async Task Export([FromQuery] LogsSearchRequestDto logsSearchRequestDto, CancellationToken cancellationToken)
    {
        var logs = await repository.ExportAsync(logsSearchRequestDto, cancellationToken);

        var fileName = $"mobyguard-audit-log-{timeProvider.GetUtcNow():yyyyMMdd-HHmm}.csv";
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        Response.Headers.CacheControl = "no-store";

        await using var writer = new StreamWriter(Response.Body, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        await AuditLogCsv.WriteAsync(writer, logs, cancellationToken);
    }
}

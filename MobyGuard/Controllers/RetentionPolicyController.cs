using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MobyGuard.Auth;
using MobyGuard.Database.Dtos.RetentionPolicyDtos;
using MobyGuard.Enumerators;
using MobyGuard.Repos;

namespace MobyGuard.Controllers;

[Authorize(Roles = Roles.Admin)]
public class RetentionPolicyController(RetentionPolicyRepository repository) : CustomBaseController
{
    [HttpGet]
    [ProducesResponseType(typeof(List<RetentionPolicyDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<List<RetentionPolicyDto>>> GetAll()
    {
        var result = await repository.GetAll();
        return HandleResult(result);
    }

    [HttpGet("{id}")]
    [ProducesResponseType(typeof(RetentionPolicyDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RetentionPolicyDto>> GetById([FromRoute] int id)
    {
        var result = await repository.GetById(id);
        return HandleResult(result);
    }

    [HttpPost]
    [ProducesResponseType(typeof(RetentionPolicyDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RetentionPolicyDto>> Add([FromBody] SaveRetentionPolicyDto dto)
    {
        var result = await repository.Add(dto);
        return HandleCreatedAtActionResult(result, nameof(GetById), policy => new { id = policy.Id });
    }

    [HttpPut("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> Update([FromRoute] int id, [FromBody] SaveRetentionPolicyDto dto)
    {
        var result = await repository.Update(id, dto);
        return HandleResult(result);
    }

    [HttpDelete("{id}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> DeleteById([FromRoute] int id)
    {
        var result = await repository.DeleteById(id);
        return HandleResult(result);
    }

    /// <summary>
    /// Starts a run and answers 202 at once with the run to follow at <c>runs/{runId}</c>; its report is there once
    /// the status is Completed. A large registry would otherwise outlast a reverse proxy's timeout.
    /// </summary>
    [HttpPost("{id}/run")]
    [ProducesResponseType(typeof(RetentionRunDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RetentionRunDto>> ExecutePolicy(
        [FromRoute] int id,
        [FromQuery] bool dryRun = false)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.StartRun(
            id,
            dryRun,
            callerId,
            HttpContext.Connection.RemoteIpAddress);

        if (result.Status == RepositoryStatus.Success && result.Data is not null)
        {
            return AcceptedAtAction(nameof(GetRun), new { runId = result.Data.RunId }, result.Data);
        }

        return HandleResult(result);
    }

    /// <summary>Runs started from the dashboard that are in progress or finished within the last hour.</summary>
    [HttpGet("runs")]
    [ProducesResponseType(typeof(List<RetentionRunDto>), StatusCodes.Status200OK)]
    public ActionResult<List<RetentionRunDto>> GetRuns() => HandleResult(repository.GetRuns());

    [HttpGet("runs/{runId}")]
    [ProducesResponseType(typeof(RetentionRunDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    public ActionResult<RetentionRunDto> GetRun([FromRoute] string runId) => HandleResult(repository.GetRun(runId));
}

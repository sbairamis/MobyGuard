using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MobyGuard.Auth;
using MobyGuard.Classes;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Enumerators;
using MobyGuard.Repos;

namespace MobyGuard.Controllers;

[Authorize(Roles = $"{Roles.Admin}, {Roles.User}")]
public class RegistryController(
    RegistryRepository repository,
    RegistryEventRepository events) : CustomBaseController
{
    [HttpGet("repositories")]
    [ProducesResponseType(typeof(List<RegistryRepositoryDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<List<RegistryRepositoryDto>>> GetRepositories(
        [FromQuery] string? search = null,
        [FromQuery] bool refresh = false)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.GetRepositories(callerId, search, refresh);

        return HandleResult(result);
    }

    [HttpPut("repositories/pins")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> PinRepository([FromQuery] string repositoryName)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.PinRepository(repositoryName, callerId);

        return HandleResult(result);
    }

    [HttpDelete("repositories/pins")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> UnpinRepository([FromQuery] string repositoryName)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.UnpinRepository(repositoryName, callerId);

        return HandleResult(result);
    }

    [HttpGet("tags")]
    [ProducesResponseType(typeof(RegistryRepositoryTagsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryRepositoryTagsDto>> GetTags(
        [FromQuery] string repositoryName,
        [FromQuery] bool refresh = false)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.GetTags(repositoryName, callerId, refresh);

        return HandleResult(result);
    }

    [HttpGet("manifest")]
    [ProducesResponseType(typeof(RegistryManifestDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryManifestDto>> GetManifest(
        [FromQuery] string repositoryName,
        [FromQuery] string reference,
        [FromQuery] string? platformDigest = null)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.GetManifest(repositoryName, reference, callerId, platformDigest);

        return HandleResult(result);
    }

    [HttpGet("manifest/tags")]
    [ProducesResponseType(typeof(RegistryManifestTagsDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryManifestTagsDto>> GetManifestTags(
        [FromQuery] string repositoryName,
        [FromQuery] string reference)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.GetManifestTags(repositoryName, reference, callerId);

        return HandleResult(result);
    }

    [HttpDelete("manifest")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult> DeleteManifest(
        [FromQuery] string repositoryName,
        [FromQuery] string reference)
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.DeleteManifest(
            repositoryName,
            reference,
            callerId,
            HttpContext.Connection.RemoteIpAddress);

        return HandleResult(result);
    }

    // Keeps the server's default body limit: the registry sends an event again and again until it is accepted, so
    // refusing a large one would hold back every event after it.
    [AllowAnonymous]
    [RequireRegistryEventSecret]
    [HttpPost("events")]
    [ProducesResponseType(typeof(RegistryWebhookResultDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryWebhookResultDto>> ReceiveWebhookEvents(
        [FromBody] RegistryEventEnvelopeDto? envelope)
    {
        var result = await events.ProcessEvents(envelope, HttpContext.Connection.RemoteIpAddress);

        return HandleResult(result);
    }

    [HttpGet("garbage-collection")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(typeof(RegistryGarbageCollectionStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryGarbageCollectionStatusDto>> GetGarbageCollectionStatus()
    {
        var result = await repository.GetGarbageCollectionStatus();

        return HandleResult(result);
    }

    [HttpPost("garbage-collection/acknowledge")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(typeof(RegistryGarbageCollectionStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError)]
    public async Task<ActionResult<RegistryGarbageCollectionStatusDto>> AcknowledgeGarbageCollection()
    {
        if (!TryGetCallerId(out var callerId))
        {
            return Unauthorized();
        }

        var result = await repository.AcknowledgeGarbageCollection(
            callerId,
            HttpContext.Connection.RemoteIpAddress);

        return HandleResult(result);
    }
}

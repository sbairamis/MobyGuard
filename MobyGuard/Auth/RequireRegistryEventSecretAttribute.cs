using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using MobyGuard.Classes;

namespace MobyGuard.Auth;

/// <summary>
/// Refuses a request without the registry's shared secret (<see cref="RegistryEventAuthenticator"/>). It runs before
/// the body is read, so an anonymous client cannot make the server parse one.
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class RequireRegistryEventSecretAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var services = context.HttpContext.RequestServices;
        if (services.GetRequiredService<RegistryEventAuthenticator>().IsAuthorized(context.HttpContext.Request))
        {
            return;
        }

        var problem = services.GetRequiredService<ProblemDetailsFactory>().CreateProblemDetails(
            context.HttpContext,
            StatusCodes.Status401Unauthorized,
            detail: ResponseMessages.InvalidCredentials);

        context.Result = new ObjectResult(problem) { StatusCode = StatusCodes.Status401Unauthorized };
    }
}

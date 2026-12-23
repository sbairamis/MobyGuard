using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using MobyGuard.Classes;
using MobyGuard.Helpers;

namespace MobyGuard.Middleware;

/// <summary>
/// Answers an exception no endpoint handled with the same response as any other server failure: status 500 and the
/// "_internalServerError" code the dashboard translates. The exception is logged and never sent to the client.
/// A request the server could not read, such as one with a body over the limit, is the client's error and keeps its
/// own status.
/// </summary>
public sealed class UnexpectedErrorHandler(
    IProblemDetailsService problemDetailsService,
    ILogger<UnexpectedErrorHandler> logger) : IExceptionHandler
{
    public ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is BadHttpRequestException badRequest)
        {
            logger.LogInformation(
                "Refused {Method} {Path} with status {StatusCode}: {Reason}",
                LogSanitizer.Clean(httpContext.Request.Method),
                LogSanitizer.Clean(httpContext.Request.Path.Value),
                badRequest.StatusCode,
                LogSanitizer.Clean(badRequest.Message));

            httpContext.Response.StatusCode = badRequest.StatusCode;

            return problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = new ProblemDetails { Status = badRequest.StatusCode }
            });
        }

        logger.LogError(
            exception,
            "An unexpected error occurred while handling {Method} {Path}",
            LogSanitizer.Clean(httpContext.Request.Method),
            LogSanitizer.Clean(httpContext.Request.Path.Value));

        httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;

        return problemDetailsService.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Detail = ResponseMessages.InternalServerError
            }
        });
    }
}

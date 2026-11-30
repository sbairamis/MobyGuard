using Microsoft.AspNetCore.Mvc;

namespace MobyGuard.Middleware;

public static class SecurityMiddlewareExtensions
{
    private const string ContentSecurityPolicy =
        "default-src 'self'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data:; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "frame-ancestors 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.TryAdd("X-Content-Type-Options", "nosniff");
                headers.TryAdd("X-Frame-Options", "DENY");
                headers.TryAdd("Referrer-Policy", "no-referrer");
                headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");
                headers.TryAdd("Content-Security-Policy", ContentSecurityPolicy);

                if (context.Request.IsHttps)
                {
                    headers.TryAdd("Strict-Transport-Security", "max-age=31536000; includeSubDomains");
                }

                return Task.CompletedTask;
            });

            await next();
        });
    }

    public static IApplicationBuilder UseCsrfProtection(this IApplicationBuilder app)
    {
        return app.Use(async (context, next) =>
        {
            var method = context.Request.Method;
            var isMutating = HttpMethods.IsPost(method)
                             || HttpMethods.IsPut(method)
                             || HttpMethods.IsPatch(method)
                             || HttpMethods.IsDelete(method);

            if (!isMutating)
            {
                await next();
                return;
            }

            var path = context.Request.Path;

            // Inbound Docker Registry webhook uses a shared secret, not browser cookies.
            if (path.Equals("/api/v1/Registry/events", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            // Always block cross-site/sibling-subdomain Fetch Metadata, mismatched Origin, or mismatched Referer on mutating requests.
            if (!IsSameOriginBrowserRequest(context.Request))
            {
                await RejectCsrfAsync(context);
                return;
            }

            await next();
        });
    }

    private static async Task RejectCsrfAsync(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status403Forbidden,
            Title = "Forbidden",
            Detail = "_csrfValidationFailed"
        });
    }

    private static bool IsSameOriginBrowserRequest(HttpRequest request)
    {
        var expectedOrigin = $"{request.Scheme}://{request.Host}";

        // 1. Reject cross-site and sibling-subdomain ("same-site") browser requests via Fetch Metadata.
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var secFetchSiteValues))
        {
            var secFetchSite = secFetchSiteValues.ToString().Trim();
            if (!string.IsNullOrEmpty(secFetchSite)
                && !string.Equals(secFetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(secFetchSite, "none", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        // 2. If Origin is supplied, it must exactly match the request scheme + host (rejecting "null" and cross-origin).
        if (request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString().Trim();
            if (!string.IsNullOrEmpty(origin))
            {
                if (!string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                return true;
            }
        }

        // 3. Fallback to Referer when Origin is absent on older browsers.
        if (request.Headers.TryGetValue("Referer", out var refererValues))
        {
            var referer = refererValues.ToString().Trim();
            if (!string.IsNullOrEmpty(referer))
            {
                if (!Uri.TryCreate(referer, UriKind.Absolute, out var refererUri))
                {
                    return false;
                }

                var refererOrigin = $"{refererUri.Scheme}://{refererUri.Authority}";
                if (!string.Equals(refererOrigin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }
}

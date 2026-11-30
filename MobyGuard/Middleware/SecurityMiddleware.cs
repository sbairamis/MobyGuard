using Microsoft.AspNetCore.Mvc;

namespace MobyGuard.Middleware;

public static class SecurityMiddlewareExtensions
{
    public const string CsrfHeaderName = "X-Requested-With";
    public const string CsrfHeaderValue = "XMLHttpRequest";
    private const string SessionCookieName = "mobyguard_session";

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

            // Always block cross-site/sibling-subdomain Fetch Metadata or mismatched Origin on mutating requests.
            if (!IsSameOriginBrowserRequest(context.Request))
            {
                await RejectCsrfAsync(context);
                return;
            }

            // Bootstrap/credential endpoints do not rely on cookie auth, even if a stale cookie is present.
            if (path.Equals("/api/v1/User/login", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/v1/User/setup", StringComparison.OrdinalIgnoreCase)
                || path.Equals("/api/v1/User/verify-setup-token", StringComparison.OrdinalIgnoreCase))
            {
                await next();
                return;
            }

            var hasSessionContext = context.User.Identity?.IsAuthenticated == true
                                    || context.Request.Cookies.ContainsKey(SessionCookieName);

            if (!hasSessionContext)
            {
                await next();
                return;
            }

            if (!HasValidCsrfHeader(context.Request))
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

        // 2. If Origin is supplied, it must exactly match the request scheme + host.
        if (request.Headers.TryGetValue("Origin", out var originValues))
        {
            var origin = originValues.ToString().Trim();
            if (!string.IsNullOrEmpty(origin))
            {
                var expectedOrigin = $"{request.Scheme}://{request.Host}";
                if (!string.Equals(origin, expectedOrigin, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool HasValidCsrfHeader(HttpRequest request)
    {
        // Require custom non-simple header so plain HTML forms and cross-origin simple requests cannot trigger mutations.
        return request.Headers.TryGetValue(CsrfHeaderName, out var requestedWith)
               && string.Equals(requestedWith.ToString().Trim(), CsrfHeaderValue, StringComparison.OrdinalIgnoreCase);
    }
}

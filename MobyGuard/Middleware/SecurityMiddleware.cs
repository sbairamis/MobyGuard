using Microsoft.AspNetCore.Mvc;
using MobyGuard.Services;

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

    /// <summary>
    /// Logs one warning when a request carries X-Forwarded-For/Proto from a peer that is not a trusted proxy.
    /// Must run after UseForwardedHeaders, which moves the values it applies into X-Original-* headers.
    /// </summary>
    public static IApplicationBuilder UseUntrustedProxyWarning(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("MobyGuard.Middleware.ForwardedHeaders");
        var warned = 0;

        return app.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;

            if ((headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Forwarded-Proto"))
                && !headers.ContainsKey("X-Original-For")
                && !headers.ContainsKey("X-Original-Proto")
                && Interlocked.Exchange(ref warned, 1) == 0)
            {
                logger.LogWarning(
                    "Ignoring X-Forwarded-For/X-Forwarded-Proto from {RemoteIp}: forwarded headers are accepted only from loopback and private network addresses. "
                    + "If this is your reverse proxy, every client appears with its IP in audit logs and login lockouts, and session cookies are not marked Secure. "
                    + "Connect the proxy to MobyGuard over a private network, such as a shared Docker network.",
                    AuditService.FormatIp(context.Connection.RemoteIpAddress));
            }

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
        // 1. Fetch Metadata is set by the browser and cannot be forged by page scripts, so when present it decides:
        //    only same-origin (or user-initiated "none") requests pass; cross-site and sibling-subdomain requests fail.
        //    It does not depend on the scheme MobyGuard sees, which can be http behind a TLS-terminating proxy.
        var secFetchSite = request.Headers["Sec-Fetch-Site"].ToString().Trim();
        if (!string.IsNullOrEmpty(secFetchSite))
        {
            return string.Equals(secFetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(secFetchSite, "none", StringComparison.OrdinalIgnoreCase);
        }

        // 2. Browsers without Fetch Metadata: Origin, or Referer when Origin is absent, must name this host and port
        //    (rejecting "null" and cross-origin values). The scheme is not compared, for the same proxy reason.
        var origin = request.Headers.Origin.ToString().Trim();
        if (!string.IsNullOrEmpty(origin))
        {
            return MatchesRequestHost(origin, request);
        }

        var referer = request.Headers.Referer.ToString().Trim();
        if (!string.IsNullOrEmpty(referer))
        {
            return MatchesRequestHost(referer, request);
        }

        // 3. No browser headers at all: a non-browser client, which cannot carry a victim's SameSite=Strict cookie.
        return true;
    }

    private static bool MatchesRequestHost(string originOrReferer, HttpRequest request)
    {
        if (!Uri.TryCreate(originOrReferer, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || !request.Host.HasValue)
        {
            return false;
        }

        // A Host header without a port means the browser used the default port of its own scheme.
        var requestPort = request.Host.Port ?? (uri.Scheme == Uri.UriSchemeHttps ? 443 : 80);

        return string.Equals(uri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
               && uri.Port == requestPort;
    }
}

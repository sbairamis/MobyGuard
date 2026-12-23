using System.Net;
using System.Net.Http.Json;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;

namespace MobyGuard.Tests;

public class SecurityMiddlewareTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public SecurityMiddlewareTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData("registry.example.com", HttpStatusCode.OK)]
    [InlineData("localhost", HttpStatusCode.OK)]
    [InlineData("mobyguard", HttpStatusCode.OK)]
    [InlineData("MobyGuard", HttpStatusCode.OK)]
    [InlineData("other.example.com", HttpStatusCode.BadRequest)]
    public async Task HostFiltering_AlwaysAcceptsTheHealthCheckAndRegistryNames_BesideTheConfiguredDomain(string host, HttpStatusCode expected)
    {
        // A deployment that lists only its own domain, as docs/deployment.md now says to.
        await using var factory = _factory.WithWebHostBuilder(builder => builder.UseSetting("AllowedHosts", "registry.example.com"));
        var client = factory.CreateClient();

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/health");
        req.Headers.Host = host;
        var res = await client.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.Equal(expected, res.StatusCode);
    }

    [Fact]
    public void HostFiltering_AddsTheInternalNamesOnce_AndLeavesAWildcardAlone()
    {
        Assert.Equal(
            ["registry.example.com", "localhost", "mobyguard"],
            MobyGuard.Configuration.HostFilteringSetup.WithInternalHosts(["registry.example.com"]));
        Assert.Equal(
            ["registry.example.com", "Localhost", "mobyguard"],
            MobyGuard.Configuration.HostFilteringSetup.WithInternalHosts([" registry.example.com", "Localhost", "", "mobyguard"]));
        Assert.Equal(["*"], MobyGuard.Configuration.HostFilteringSetup.WithInternalHosts(["*"]));
        Assert.Equal(["example.com", "[::]"], MobyGuard.Configuration.HostFilteringSetup.WithInternalHosts(["example.com", "[::]"]));
    }

    [Fact]
    public async Task Responses_IncludeHardenedSecurityHeaders_AndHstsOverHttps()
    {
        var client = _factory.CreateClient();

        var healthRes = await client.GetAsync("/api/v1/health", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, healthRes.StatusCode);

        Assert.Equal("nosniff", healthRes.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", healthRes.Headers.GetValues("X-Frame-Options").Single());
        Assert.Equal("no-referrer", healthRes.Headers.GetValues("Referrer-Policy").Single());
        Assert.Contains("camera=()", healthRes.Headers.GetValues("Permissions-Policy").Single());
        var csp = healthRes.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.False(healthRes.Headers.Contains("Strict-Transport-Security"));

        // A forwarded scheme from a public address (not a proxy on a private network) is ignored: still http, no HSTS.
        using var forwardedReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/health");
        forwardedReq.Headers.Add(CustomWebApplicationFactory.TestClientAddressHeader, "203.0.113.50");
        forwardedReq.Headers.Add("X-Forwarded-Proto", "https");
        var forwardedRes = await client.SendAsync(forwardedReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, forwardedRes.StatusCode);
        Assert.False(forwardedRes.Headers.Contains("Strict-Transport-Security"));

        // Over HTTPS, HSTS must also be emitted.
        using var httpsReq = new HttpRequestMessage(HttpMethod.Get, "https://localhost/api/v1/health");
        var httpsRes = await client.SendAsync(httpsReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, httpsRes.StatusCode);
        Assert.Contains("max-age=", httpsRes.Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task CsrfProtection_BlocksCrossSiteFetchMetadata_MismatchedOriginAndReferer_WhileAllowingNonBrowserClients()
    {
        var loginClient = _factory.CreateClient();
        var loginRes = await loginClient.PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = "Admin", Password = "admin" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);

        var cookieHeader = loginRes.Headers.GetValues("Set-Cookie")
            .First(c => c.StartsWith("mobyguard_session=", StringComparison.OrdinalIgnoreCase))
            .Split(';', 2)[0];

        // 1. Non-browser HttpClient (e.g. WinForms) with cookie and no browser Origin/Sec-Fetch-Site -> 200 OK
        var nativeClient = _factory.CreateClient();
        nativeClient.DefaultRequestHeaders.Add("Cookie", cookieHeader);
        var nativeRes = await nativeClient.PostAsync(
            "/api/v1/Registry/garbage-collection/acknowledge",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, nativeRes.StatusCode);

        // 2. Cross-site and sibling-subdomain ("same-site") Sec-Fetch-Site -> 403 Forbidden
        foreach (var badFetchSite in new[] { "cross-site", "same-site" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge");
            req.Headers.Add("Cookie", cookieHeader);
            req.Headers.Add("Sec-Fetch-Site", badFetchSite);

            var res = await _factory.CreateClient().SendAsync(req, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // 3. Mismatched or null Origin -> 403 Forbidden
        foreach (var badOrigin in new[] { "https://evil.example.com", "null" })
        {
            using var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge");
            badOriginReq.Headers.Add("Cookie", cookieHeader);
            badOriginReq.Headers.Add("Origin", badOrigin);

            var badOriginRes = await _factory.CreateClient().SendAsync(badOriginReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);
        }

        // 4. Mismatched Referer when Origin is absent -> 403 Forbidden
        using (var badRefererReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge"))
        {
            badRefererReq.Headers.Add("Cookie", cookieHeader);
            badRefererReq.Headers.Add("Referer", "https://evil.example.com/attack");

            var badRefererRes = await _factory.CreateClient().SendAsync(badRefererReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, badRefererRes.StatusCode);
        }

        // 5. Valid same-origin Origin + Sec-Fetch-Site -> 200 OK
        using (var validReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge"))
        {
            validReq.Headers.Add("Cookie", cookieHeader);
            validReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            validReq.Headers.Add("Origin", "http://localhost");

            var validRes = await _factory.CreateClient().SendAsync(validReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, validRes.StatusCode);
        }

        // 6. Inbound Registry events endpoint skips browser CSRF checks
        var webhookClient = _factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        var eventsRes = await webhookClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            new RegistryEventEnvelopeDto { Events = [] },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, eventsRes.StatusCode);
    }

    // Behind a TLS-terminating reverse proxy MobyGuard sees plain http while the browser sends an https Origin.
    // Same-origin browser requests must still be accepted.
    [Fact]
    public async Task CsrfProtection_AllowsSameOriginBrowserLogin_WhenProxySchemeIsNotForwarded()
    {
        // Modern browser: Sec-Fetch-Site is authoritative.
        using (var loginReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/User/login"))
        {
            loginReq.Content = JsonContent.Create(new LoginUserDto { Username = "Admin", Password = "admin" });
            loginReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            loginReq.Headers.Add("Origin", "https://localhost");

            var loginRes = await _factory.CreateClient().SendAsync(loginReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);
        }

        // Browser without Fetch Metadata: the Origin host must match, the scheme cannot be relied on.
        using (var legacyReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/User/login"))
        {
            legacyReq.Content = JsonContent.Create(new LoginUserDto { Username = "Admin", Password = "admin" });
            legacyReq.Headers.Add("Origin", "https://localhost");

            var legacyRes = await _factory.CreateClient().SendAsync(legacyReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, legacyRes.StatusCode);
        }

        // A different host or port is still rejected.
        foreach (var badOrigin in new[] { "https://evil.example.com", "https://localhost:8443" })
        {
            using var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/User/login");
            badReq.Content = JsonContent.Create(new LoginUserDto { Username = "Admin", Password = "admin" });
            badReq.Headers.Add("Origin", badOrigin);

            var badRes = await _factory.CreateClient().SendAsync(badReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, badRes.StatusCode);
        }
    }
}

using System.Net;
using System.Net.Http.Json;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;

namespace Tests;

public class SecurityMiddlewareTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public SecurityMiddlewareTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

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

        // Over HTTPS (via trusted X-Forwarded-Proto), HSTS must also be emitted.
        using var httpsReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/health");
        httpsReq.Headers.Add("X-Forwarded-Proto", "https");
        var httpsRes = await client.SendAsync(httpsReq, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, httpsRes.StatusCode);
        Assert.Contains("max-age=", httpsRes.Headers.GetValues("Strict-Transport-Security").Single());
    }

    [Fact]
    public async Task CsrfProtection_BlocksMissingHeader_CrossSiteFetchMetadata_AndMismatchedOrigin()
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

        // 1. Bodyless state-changing POST without X-Requested-With -> 403 Forbidden
        var noHeaderClient = _factory.CreateClient();
        noHeaderClient.DefaultRequestHeaders.Add("Cookie", cookieHeader);
        var noHeaderRes = await noHeaderClient.PostAsync(
            "/api/v1/Registry/garbage-collection/acknowledge",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, noHeaderRes.StatusCode);

        // 2. Cross-site and sibling-subdomain ("same-site") Sec-Fetch-Site -> 403 Forbidden even with header
        foreach (var badFetchSite in new[] { "cross-site", "same-site" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge");
            req.Headers.Add("Cookie", cookieHeader);
            req.Headers.Add("X-Requested-With", "XMLHttpRequest");
            req.Headers.Add("Sec-Fetch-Site", badFetchSite);

            var res = await _factory.CreateClient().SendAsync(req, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        }

        // 3. Mismatched Origin -> 403 Forbidden
        using (var badOriginReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge"))
        {
            badOriginReq.Headers.Add("Cookie", cookieHeader);
            badOriginReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
            badOriginReq.Headers.Add("Origin", "https://evil.example.com");

            var badOriginRes = await _factory.CreateClient().SendAsync(badOriginReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Forbidden, badOriginRes.StatusCode);
        }

        // 4. Valid same-origin Origin + Sec-Fetch-Site + X-Requested-With -> 200 OK
        using (var validReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/garbage-collection/acknowledge"))
        {
            validReq.Headers.Add("Cookie", cookieHeader);
            validReq.Headers.Add("X-Requested-With", "XMLHttpRequest");
            validReq.Headers.Add("Sec-Fetch-Site", "same-origin");
            validReq.Headers.Add("Origin", "http://localhost");

            var validRes = await _factory.CreateClient().SendAsync(validReq, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, validRes.StatusCode);
        }

        // 5. Inbound Registry events endpoint does not require X-Requested-With
        var webhookClient = _factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        var eventsRes = await webhookClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            new RegistryEventEnvelopeDto { Events = [] },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, eventsRes.StatusCode);
    }
}

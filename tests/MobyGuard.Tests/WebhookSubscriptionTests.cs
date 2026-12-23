using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MobyGuard.Classes;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.WebhookSubscriptionDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;
using MobyGuard.Pagination;
using MobyGuard.Services;

namespace MobyGuard.Tests;

public class WebhookSubscriptionTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public WebhookSubscriptionTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task CrudAndValidation_EnforcesAdminOnly_ProviderAndUrlConstraints()
    {
        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        var forbiddenRes = await userClient.GetAsync("/api/v1/WebhookSubscription", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenRes.StatusCode);

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // 1. Unsupported provider -> 400 BadRequest
        var badProviderRes = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Invalid Provider",
                Provider = "UnsupportedApp",
                TargetUrl = "https://hooks.slack.com/services/T00/B00/X00",
                RepositoryPattern = "*"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badProviderRes.StatusCode);
        var badProviderProblem = await badProviderRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidWebhookSubscription, badProviderProblem!.Detail);

        // 2. Create Slack webhook -> 201 Created
        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "DevOps Slack Alerts",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T00/B00/X00",
                RepositoryPattern = "team-a/*",
                NotifyOnPush = true,
                NotifyOnDelete = true,
                NotifyOnRetention = false,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("Slack", created.Provider);

        // 3. Update to Discord -> 204 NoContent
        var updateRes = await adminClient.PutAsJsonAsync(
            $"/api/v1/WebhookSubscription/{created.Id}",
            new SaveWebhookSubscriptionDto
            {
                Name = "DevOps Discord Alerts",
                Provider = "Discord",
                TargetUrl = "https://discord.com/api/webhooks/12345/abcdef",
                RepositoryPattern = "*",
                NotifyOnPush = true,
                NotifyOnDelete = false,
                NotifyOnRetention = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, updateRes.StatusCode);

        // 4. Delete -> 204 NoContent
        var deleteRes = await adminClient.DeleteAsync(
            $"/api/v1/WebhookSubscription/{created.Id}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);

        // Verify audit trail records actor, target webhook name, and host (never full secret URL path)
        var logs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=20",
            TestContext.Current.CancellationToken);
        Assert.NotNull(logs);

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Webhook_Created)
            && l.Username == "Admin"
            && l.Target == "DevOps Slack Alerts"
            && l.Details.Contains("hooks.slack.com")
            && !l.Details.Contains("T00/B00/X00"));

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Webhook_Updated)
            && l.Username == "Admin"
            && l.Target == "DevOps Discord Alerts"
            && l.Details.Contains("discord.com")
            && !l.Details.Contains("12345/abcdef"));

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Webhook_Deleted)
            && l.Username == "Admin"
            && l.Target == "DevOps Discord Alerts");
    }

    [Fact]
    public async Task RepositoryPatterns_ChannelsTakeSeveral_AndARetentionRunReachesChannelsCoveringAnyOfItsPatterns()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        async Task<WebhookSubscriptionDto> AddChannelAsync(string name, string pattern)
        {
            var res = await adminClient.PostAsJsonAsync(
                "/api/v1/WebhookSubscription",
                new SaveWebhookSubscriptionDto
                {
                    Name = name,
                    Provider = "Slack",
                    TargetUrl = $"https://hooks.slack.com/services/T1/B1/{name}",
                    RepositoryPattern = pattern,
                    NotifyOnPush = true,
                    NotifyOnDelete = true,
                    NotifyOnRetention = true,
                    IsEnabled = true
                },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            var created = await res.Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotNull(created);
            return created;
        }

        // Commas or semicolons separate patterns; case and repeats do not matter.
        var several = await AddChannelAsync("several", "team-a/api, CI/*;team-a/api");
        Assert.Equal("ci/*,team-a/api", several.RepositoryPattern);
        await AddChannelAsync("namespace", "team-a/*");
        await AddChannelAsync("one-repo", "team-a/api");
        await AddChannelAsync("other-team", "ops/*");
        await AddChannelAsync("everything", "*");

        // One invalid pattern rejects the whole list.
        var badRes = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "bad",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T1/B1/bad",
                RepositoryPattern = "team-a/api, team a/web",
                NotifyOnPush = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        var badProblem = await badRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidRepositoryPattern, badProblem!.Detail);

        using var scope = _factory.Services.CreateScope();
        var dispatcher = scope.ServiceProvider.GetRequiredService<OutboundWebhookDispatcher>();
        string[] Notified() => _factory.OutboundWebhookHandler.ReceivedRequests
            .Select(r => r.Url[(r.Url.LastIndexOf('/') + 1)..])
            .Order(StringComparer.Ordinal)
            .ToArray();

        // A push to one repository reaches every channel that covers it.
        _factory.OutboundWebhookHandler.Reset();
        Assert.Equal(4, await dispatcher.DispatchEventAsync("push", "admin", "team-a/api", "latest"));
        Assert.Equal(["everything", "namespace", "one-repo", "several"], Notified());

        // A retention run names its policy's patterns. A channel hears about it when it covers any of them;
        // a channel for one repository does not cover a whole namespace.
        _factory.OutboundWebhookHandler.Reset();
        Assert.Equal(3, await dispatcher.DispatchEventAsync("retention", "admin", "ci/*,team-a/*", "policy 'x' deleted 0 tag(s)"));
        Assert.Equal(["everything", "namespace", "several"], Notified());
    }

    [Fact]
    public async Task SlackDiscordAndTeamsFormats_AreVerifiedOnTestAndLivePushEvents()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // 1. Create Slack, Discord, and Microsoft Teams subscriptions
        var slackSub = await (await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Slack Channel",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T111/B222/S333",
                RepositoryPattern = "team-a/*",
                NotifyOnPush = true,
                NotifyOnDelete = true,
                NotifyOnRetention = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);

        var discordSub = await (await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Discord Channel",
                Provider = "Discord",
                TargetUrl = "https://discord.com/api/webhooks/999/discord-token",
                RepositoryPattern = "team-a/*",
                NotifyOnPush = true,
                NotifyOnDelete = true,
                NotifyOnRetention = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);

        var teamsSub = await (await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Teams Channel",
                Provider = "Teams",
                TargetUrl = "https://prod-00.westus.logic.azure.com/workflows/teams-token",
                RepositoryPattern = "team-a/*",
                NotifyOnPush = true,
                NotifyOnDelete = true,
                NotifyOnRetention = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken)).Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(slackSub);
        Assert.NotNull(discordSub);
        Assert.NotNull(teamsSub);

        // 2. Test Slack webhook and verify Slack Block Kit + root text format
        var testSlackRes = await adminClient.PostAsync(
            $"/api/v1/WebhookSubscription/{slackSub.Id}/test",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, testSlackRes.StatusCode);

        var slackReq = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests, r => r.Url.Contains("slack.com"));
        using (var slackDoc = JsonDocument.Parse(slackReq.Body))
        {
            Assert.True(slackDoc.RootElement.TryGetProperty("text", out var textProp));
            Assert.Contains("MobyGuard: Test Notification", textProp.GetString());
            Assert.True(slackDoc.RootElement.TryGetProperty("blocks", out var blocksProp));
            Assert.Equal(JsonValueKind.Array, blocksProp.ValueKind);
            Assert.Equal("header", blocksProp[0].GetProperty("type").GetString());
            Assert.Equal("section", blocksProp[1].GetProperty("type").GetString());
        }

        // 3. Test Discord webhook and verify Discord Embeds format
        var testDiscordRes = await adminClient.PostAsync(
            $"/api/v1/WebhookSubscription/{discordSub.Id}/test",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, testDiscordRes.StatusCode);

        var discordReq = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests, r => r.Url.Contains("discord.com"));
        using (var discordDoc = JsonDocument.Parse(discordReq.Body))
        {
            Assert.Equal("MobyGuard", discordDoc.RootElement.GetProperty("username").GetString());
            Assert.True(discordDoc.RootElement.TryGetProperty("content", out _));
            var embeds = discordDoc.RootElement.GetProperty("embeds");
            Assert.Equal(JsonValueKind.Array, embeds.ValueKind);
            var firstEmbed = embeds[0];
            Assert.Equal("MobyGuard: Test Notification", firstEmbed.GetProperty("title").GetString());
            Assert.True(firstEmbed.TryGetProperty("color", out _));
            Assert.True(firstEmbed.TryGetProperty("fields", out var fieldsProp));
            Assert.Equal(3, fieldsProp.GetArrayLength());
        }

        // 4. Test Microsoft Teams webhook and verify Adaptive Card v1.2 format
        var testTeamsRes = await adminClient.PostAsync(
            $"/api/v1/WebhookSubscription/{teamsSub.Id}/test",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, testTeamsRes.StatusCode);

        var teamsReq = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests, r => r.Url.Contains("logic.azure.com"));
        using (var teamsDoc = JsonDocument.Parse(teamsReq.Body))
        {
            Assert.Equal("message", teamsDoc.RootElement.GetProperty("type").GetString());
            var attachment = teamsDoc.RootElement.GetProperty("attachments")[0];
            Assert.Equal("application/vnd.microsoft.card.adaptive", attachment.GetProperty("contentType").GetString());
            var cardContent = attachment.GetProperty("content");
            Assert.Equal("AdaptiveCard", cardContent.GetProperty("type").GetString());
            Assert.Equal("1.2", cardContent.GetProperty("version").GetString());
            Assert.Equal("http://adaptivecards.io/schemas/adaptive-card.json", cardContent.GetProperty("body").GetArrayLength() > 0
                ? cardContent.GetProperty("$schema").GetString()
                : string.Empty);
        }

        // 5. Trigger a live Registry Push event on team-a/demo-app:v2.0.0 and verify all 3 webhooks receive it
        _factory.OutboundWebhookHandler.Reset();

        var webhookEnvelope = new RegistryEventEnvelopeDto
        {
            Events =
            [
                new RegistryEventItemDto
                {
                    Action = "push",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.oci.image.manifest.v1+json",
                        Repository = "team-a/demo-app",
                        Tag = "v2.0.0",
                        Digest = FakeDockerRegistryHandler.DemoDigest
                    },
                    Actor = new RegistryEventActorDto { Name = "Admin" },
                    Request = new RegistryEventRequestDto { Addr = "198.51.100.42:54321" }
                }
            ]
        };

        using var pushEventRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v1/Registry/events")
        {
            Content = JsonContent.Create(webhookEnvelope)
        };
        pushEventRequest.Headers.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);

        var pushEventRes = await adminClient.SendAsync(
            pushEventRequest,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, pushEventRes.StatusCode);

        await _factory.WaitForOutboundWebhooksAsync();
        Assert.Equal(3, _factory.OutboundWebhookHandler.ReceivedRequests.Count);
        Assert.All(_factory.OutboundWebhookHandler.ReceivedRequests, req =>
        {
            Assert.Contains("team-a/demo-app:v2.0.0", req.Body);
        });

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=20",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        Assert.Contains(auditLogs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Webhook_Tested)
            && l.Username == "Admin"
            && l.Target == "Slack Channel"
            && l.Details.Contains("hooks.slack.com")
            && !l.Details.Contains("T111/B222/S333"));
    }

    [Fact]
    public async Task RegistryEvents_AreAnsweredBeforeSlowChatEndpoints_AndResentOrUntaggedPushesAreNotRepeated()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var created = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Slow Slack",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T1/B2/SLOW",
                RepositoryPattern = "*",
                NotifyOnPush = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var registry = _factory.CreateClient();
        registry.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);

        // What `docker buildx build --platform linux/amd64,linux/arm64 --push -t app:v5` sends: each platform image
        // and the attestation manifest untagged, then the tagged index.
        RegistryEventItemDto Push(string id, string mediaType, string? tag = null) => new()
        {
            Id = id,
            Action = "push",
            Target = new RegistryEventTargetDto
            {
                MediaType = mediaType,
                Repository = "team-a/demo-app",
                Tag = tag ?? string.Empty,
                Digest = FakeDockerRegistryHandler.DemoDigest
            },
            Request = new RegistryEventRequestDto { Addr = "198.51.100.42:5000" },
            Actor = new RegistryEventActorDto { Name = "ci-bot" }
        };

        var batch = new RegistryEventEnvelopeDto
        {
            Events =
            [
                Push("evt-amd64", "application/vnd.oci.image.manifest.v1+json"),
                Push("evt-arm64", "application/vnd.oci.image.manifest.v1+json"),
                Push("evt-attestation", "application/vnd.oci.image.manifest.v1+json"),
                Push("evt-index", "application/vnd.oci.image.index.v1+json", tag: "v5")
            ]
        };

        // The README gives the registry a 2s timeout; a chat endpoint taking 3s must not hold up the answer.
        _factory.OutboundWebhookHandler.ResponseDelay = TimeSpan.FromSeconds(3);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var first = await registry.PostAsJsonAsync("/api/v1/Registry/events", batch, TestContext.Current.CancellationToken);
        stopwatch.Stop();
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1.5), $"Registry waited {stopwatch.Elapsed} for the chat endpoint.");
        Assert.Equal(4, (await first.Content.ReadFromJsonAsync<RegistryWebhookResultDto>(cancellationToken: TestContext.Current.CancellationToken))!.ProcessedEvents);

        // The registry resends the same batch when its request times out: nothing is recorded or sent twice.
        var resent = await registry.PostAsJsonAsync("/api/v1/Registry/events", batch, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);
        Assert.Equal(0, (await resent.Content.ReadFromJsonAsync<RegistryWebhookResultDto>(cancellationToken: TestContext.Current.CancellationToken))!.ProcessedEvents);

        await _factory.WaitForOutboundWebhooksAsync();
        var delivered = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests);
        Assert.Contains("team-a/demo-app:v5", delivered.Body);

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.Equal(4, auditLogs!.Data.Count(l => l.Description == nameof(AuditLogEnums.Description.Manifest_Pushed)));

        // The delivery outcome is still recorded on the subscription, after the fact.
        var subscriptions = await adminClient.GetFromJsonAsync<List<WebhookSubscriptionDto>>(
            "/api/v1/WebhookSubscription",
            TestContext.Current.CancellationToken);
        Assert.Equal(200, Assert.Single(subscriptions!).LastStatusCode);
    }

    [Fact]
    public async Task WebhookUrls_BlockSsrfTargets_AndMaskCredentialsInApiResponses()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var blockedUrls = new[]
        {
            "http://hooks.slack.com/services/T00/B00/X00",
            "https://localhost/webhook",
            "https://127.0.0.1/webhook",
            "https://169.254.169.254/latest/meta-data/",
            "https://10.0.0.1/internal",
            "https://172.16.0.5/internal",
            "https://192.168.1.10/internal",
            "https://registry:5000/v2/",
            "https://mobyguard.internal/api",
            "https://[::1]/webhook",
            "https://[::ffff:127.0.0.1]/webhook",
            "https://[fc00::1]/webhook",
            "https://[fe80::1]/webhook",
            "https://user:pass@hooks.slack.com/services/T00/B00/X00"
        };

        foreach (var badUrl in blockedUrls)
        {
            var res = await adminClient.PostAsJsonAsync(
                "/api/v1/WebhookSubscription",
                new SaveWebhookSubscriptionDto
                {
                    Name = "SSRF Attempt",
                    Provider = "Slack",
                    TargetUrl = badUrl,
                    RepositoryPattern = "*"
                },
                TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        }

        // Verify IP validator helper directly for edge ranges (CGNAT, multicast, NAT64, public)
        Assert.False(WebhookUrlValidator.IsPublicRoutableIp(IPAddress.Parse("100.64.0.1")));
        Assert.False(WebhookUrlValidator.IsPublicRoutableIp(IPAddress.Parse("224.0.0.1")));
        Assert.False(WebhookUrlValidator.IsPublicRoutableIp(IPAddress.Parse("64:ff9b::127.0.0.1")));
        Assert.True(WebhookUrlValidator.IsPublicRoutableIp(IPAddress.Parse("8.8.8.8")));
        Assert.True(WebhookUrlValidator.IsPublicRoutableIp(IPAddress.Parse("2606:4700:4700::1111")));

        // Create a valid subscription and verify API responses mask the secret path
        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Masked Slack",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T99/B88/SECRETTOKEN",
                RepositoryPattern = "*"
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);

        var created = await createRes.Content.ReadFromJsonAsync<WebhookSubscriptionDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("https://hooks.slack.com/••••••••", created.TargetUrl);

        var fetched = await adminClient.GetFromJsonAsync<WebhookSubscriptionDto>(
            $"/api/v1/WebhookSubscription/{created.Id}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(fetched);
        Assert.Equal("https://hooks.slack.com/••••••••", fetched.TargetUrl);
        Assert.DoesNotContain("SECRETTOKEN", fetched.TargetUrl);

        // Updating with blank TargetUrl preserves the stored secret URL
        var updateRes = await adminClient.PutAsJsonAsync(
            $"/api/v1/WebhookSubscription/{created.Id}",
            new SaveWebhookSubscriptionDto
            {
                Name = "Masked Slack Renamed",
                Provider = "Slack",
                TargetUrl = "",
                RepositoryPattern = "team-a/*",
                NotifyOnPush = true,
                NotifyOnDelete = false,
                NotifyOnRetention = false,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, updateRes.StatusCode);

        _factory.OutboundWebhookHandler.Reset();
        var testRes = await adminClient.PostAsync(
            $"/api/v1/WebhookSubscription/{created.Id}/test",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, testRes.StatusCode);
        var delivered = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests);
        Assert.Equal("https://hooks.slack.com/services/T99/B88/SECRETTOKEN", delivered.Url);
    }
}

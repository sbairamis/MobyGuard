using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.RepositoryPermissionDtos;
using MobyGuard.Database.Dtos.WebhookSubscriptionDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Pagination;
using MobyGuard.Repos;

namespace MobyGuard.Tests;

public class RegistryControllerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public RegistryControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task GrantUserPullOnlyOnTeamAAsync(HttpClient adminClient)
    {
        var response = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UserId = (int)PrimaryKeys.UserTypes.User,
                RepositoryPattern = "team-a/*",
                CanPull = true,
                CanPush = false,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);

        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task GetRepositories_FiltersCatalogByCallerPermissions()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnlyOnTeamAAsync(adminClient);

        var adminRepos = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);

        Assert.NotNull(adminRepos);
        Assert.Equal(2, adminRepos.Count);
        Assert.All(adminRepos, r =>
        {
            Assert.True(r.CanPull);
            Assert.True(r.CanPush);
            Assert.True(r.CanDelete);
        });

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        var userRepos = await userClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);

        Assert.NotNull(userRepos);
        Assert.Single(userRepos);
        Assert.Equal("team-a/demo-app", userRepos[0].Name);
        Assert.True(userRepos[0].CanPull);
        Assert.False(userRepos[0].CanPush);
        Assert.False(userRepos[0].CanDelete);
    }

    [Fact]
    public async Task GetTags_And_GetManifest_EnforcesPermissionsAndReturnsMetadata()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnlyOnTeamAAsync(adminClient);

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        var forbiddenTags = await userClient.GetAsync(
            "/api/v1/Registry/tags?repositoryName=team-b/secret-app",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenTags.StatusCode);

        var tagsDto = await userClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsDto);
        Assert.Equal(["v1.0.0"], tagsDto.Tags);
        Assert.False(tagsDto.CanPush);
        Assert.False(tagsDto.CanDelete);

        var manifestDto = await userClient.GetFromJsonAsync<RegistryManifestDto>(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0",
            TestContext.Current.CancellationToken);
        Assert.NotNull(manifestDto);
        Assert.Equal("team-a/demo-app", manifestDto.Repository);
        Assert.Equal("v1.0.0", manifestDto.Reference);
        Assert.Equal(FakeDockerRegistryHandler.DemoDigest, manifestDto.Digest);
        Assert.Equal(4096, manifestDto.TotalSizeBytes);
        Assert.Equal("amd64", manifestDto.Architecture);
        Assert.Equal("linux", manifestDto.Os);
        Assert.Single(manifestDto.Layers);
    }

    [Fact]
    public async Task DeleteManifest_BlocksUserWithoutDeletePermission_AndAllowsAdminWithAuditLog()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnlyOnTeamAAsync(adminClient);

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        var forbiddenDelete = await userClient.DeleteAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenDelete.StatusCode);

        var adminDelete = await adminClient.DeleteAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, adminDelete.StatusCode);

        var tagsAfter = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsAfter);
        Assert.Empty(tagsAfter.Tags);

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        Assert.Contains(auditLogs.Data, l => l.Repository == "team-a/demo-app:v1.0.0" && l.Actions == "delete");
    }

    [Fact]
    public async Task GetManifestTags_NamesEveryTagThatGoesWithTheImage_ForCallersWhoMayDelete()
    {
        var otherDigest = "sha256:" + new string('a', 64);
        _factory.RegistryHandler.SetDemoTagManifest("pr-482", FakeDockerRegistryHandler.DemoDigest, "2026-12-09T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("latest", FakeDockerRegistryHandler.DemoDigest, "2026-12-09T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("1.25.4", otherDigest, "2024-05-03T10:00:00Z");

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnlyOnTeamAAsync(adminClient);

        var shared = await adminClient.GetFromJsonAsync<RegistryManifestTagsDto>(
            "/api/v1/Registry/manifest/tags?repositoryName=team-a/demo-app&reference=pr-482",
            TestContext.Current.CancellationToken);
        Assert.NotNull(shared);
        Assert.Equal(FakeDockerRegistryHandler.DemoDigest, shared.Digest);
        Assert.Equal(["latest", "pr-482", "v1.0.0"], shared.Tags);
        Assert.True(shared.AllTagsChecked);

        var byDigest = await adminClient.GetFromJsonAsync<RegistryManifestTagsDto>(
            $"/api/v1/Registry/manifest/tags?repositoryName=team-a/demo-app&reference={FakeDockerRegistryHandler.DemoDigest}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(byDigest);
        Assert.Equal(["latest", "pr-482", "v1.0.0"], byDigest.Tags);

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        var forbidden = await userClient.GetAsync(
            "/api/v1/Registry/manifest/tags?repositoryName=team-a/demo-app&reference=pr-482",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var unknown = await adminClient.GetAsync(
            "/api/v1/Registry/manifest/tags?repositoryName=team-a/demo-app&reference=no-such-tag",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        // A tag that cannot be read may point to the image too, so the answer says the list may be incomplete.
        _factory.RegistryHandler.FailRequests(p => p.EndsWith("/manifests/1.25.4", StringComparison.Ordinal), HttpMethod.Head);
        var partial = await adminClient.GetFromJsonAsync<RegistryManifestTagsDto>(
            "/api/v1/Registry/manifest/tags?repositoryName=team-a/demo-app&reference=pr-482",
            TestContext.Current.CancellationToken);
        Assert.NotNull(partial);
        Assert.Equal(["latest", "pr-482", "v1.0.0"], partial.Tags);
        Assert.False(partial.AllTagsChecked);
        _factory.RegistryHandler.ClearFaults();

        // What the dialog names is what the delete removes.
        var delete = await adminClient.DeleteAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=pr-482",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var tagsAfter = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsAfter);
        Assert.Equal(["1.25.4"], tagsAfter.Tags);
    }

    [Fact]
    public async Task CatalogAndTagsCaching_SearchAndForceRefresh_WorksEndToEnd()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var initialRepos = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);
        Assert.NotNull(initialRepos);
        Assert.Equal(2, initialRepos.Count);
        Assert.Equal(1, _factory.RegistryHandler.CatalogRequestCount);

        // Second request hits cache without calling upstream /v2/_catalog
        var cachedRepos = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);
        Assert.NotNull(cachedRepos);
        Assert.Equal(2, cachedRepos.Count);
        Assert.Equal(1, _factory.RegistryHandler.CatalogRequestCount);

        // Search filter works on cached catalog
        var searchedRepos = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories?search=secret",
            TestContext.Current.CancellationToken);
        Assert.NotNull(searchedRepos);
        Assert.Single(searchedRepos);
        Assert.Equal("team-b/secret-app", searchedRepos[0].Name);

        // Add repository in upstream registry; cached call still returns 2, refresh=true returns 3
        _factory.RegistryHandler.AddRepository("team-c/new-service");
        var stillCached = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);
        Assert.Equal(2, stillCached!.Count);

        var refreshedRepos = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories?refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(refreshedRepos);
        Assert.Equal(3, refreshedRepos.Count);
        Assert.Equal(2, _factory.RegistryHandler.CatalogRequestCount);

        // Tags caching and refresh=true
        var initialTags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.Equal(["v1.0.0"], initialTags!.Tags);
        Assert.Equal(1, _factory.RegistryHandler.TagsRequestCount);

        _factory.RegistryHandler.AddDemoTag("v2.0.0");
        var cachedTags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.Equal(["v1.0.0"], cachedTags!.Tags);
        Assert.Equal(1, _factory.RegistryHandler.TagsRequestCount);

        var refreshedTags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.Equal(["v1.0.0", "v2.0.0"], refreshedTags!.Tags);
        Assert.Equal(2, _factory.RegistryHandler.TagsRequestCount);
    }

    private const string DemoTagsUrl = "/api/v1/Registry/tags?repositoryName=team-a/demo-app";

    private int ManifestReads() => _factory.RegistryHandler.RequestLog.Count(r => r.StartsWith("GET /v2/team-a/demo-app/manifests/", StringComparison.Ordinal));

    private int ConfigReads() => _factory.RegistryHandler.RequestLog.Count(r => r.StartsWith("GET /v2/team-a/demo-app/blobs/", StringComparison.Ordinal));

    [Fact]
    public async Task GetTags_DescribesEachTagsImage_ItsDigestSizeAndPlatforms_AlsoFromTheCache()
    {
        _factory.RegistryHandler.AddDemoTag("multi-arch");
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        foreach (var _ in new[] { "read from the registry", "read from the cache" })
        {
            var tags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, TestContext.Current.CancellationToken);
            Assert.NotNull(tags);

            var images = tags.TagImages.ToDictionary(t => t.Tag);
            Assert.Equal(FakeDockerRegistryHandler.DemoDigest, images["v1.0.0"].Digest);
            Assert.Equal(4096, images["v1.0.0"].SizeBytes);
            Assert.Equal(["linux/amd64"], images["v1.0.0"].Platforms);

            // A multi-platform tag: its index's digest, the size of its default platform (linux/amd64), and its
            // platforms without the attestation.
            Assert.Equal(FakeDockerRegistryHandler.MultiArchIndexDigest, images["multi-arch"].Digest);
            Assert.Equal(4096, images["multi-arch"].SizeBytes);
            Assert.Equal(["linux/amd64", "linux/arm64/v8"], images["multi-arch"].Platforms);
        }
    }

    [Fact]
    public async Task GetTags_ListsTheNewestBuildFirst_AndTagsWithoutARealDateLastByName()
    {
        var registry = _factory.RegistryHandler;
        registry.SetDemoTagManifest("2.0.0", "sha256:a200000000000000000000000000000000000000000000000000000000000000", "2026-12-01T09:00:00Z");
        registry.SetDemoTagManifest("1.5.0", "sha256:a150000000000000000000000000000000000000000000000000000000000000", "2026-11-20T09:00:00Z");
        // v1.0.0 is built 2026-11-14T12:00:00Z; latest is the same image.
        registry.SetDemoTagManifest("latest", FakeDockerRegistryHandler.DemoDigest, "2026-11-14T12:00:00Z");
        registry.SetDemoTagManifest("reproducible", "sha256:a197000000000000000000000000000000000000000000000000000000000000", "1970-01-01T00:00:00Z");
        registry.SetDemoTagManifest("no-date", "sha256:a000000000000000000000000000000000000000000000000000000000000000", string.Empty);
        registry.SetDemoTagManifest("broken", "sha256:abad000000000000000000000000000000000000000000000000000000000000", "2026-12-15T09:00:00Z");
        registry.FailRequests(path => path.EndsWith("/manifests/broken", StringComparison.Ordinal), HttpMethod.Get);

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var tags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, TestContext.Current.CancellationToken);

        Assert.NotNull(tags);
        Assert.True(tags.SortedByDate);
        Assert.Equal(["2.0.0", "1.5.0", "latest", "v1.0.0", "broken", "no-date", "reproducible"], tags.Tags);
        Assert.Equal(
            [
                ("2.0.0", new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc)),
                ("1.5.0", new DateTime(2026, 11, 20, 9, 0, 0, DateTimeKind.Utc)),
                ("latest", new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc)),
                ("v1.0.0", new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc))
            ],
            tags.TagDates.Select(d => (d.Tag, d.CreatedAt.ToUniversalTime())));

        // A tag that could not be read is tried again on the next load.
        registry.ClearFaults();
        var retried = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, TestContext.Current.CancellationToken);
        Assert.Equal("broken", retried!.Tags[0]);
    }

    [Fact]
    public async Task GetTags_ReadsEachImageOnce_AndReadsAPushedTagAgain()
    {
        var registry = _factory.RegistryHandler;
        registry.SetDemoTagManifest("1.0.0", "sha256:b100000000000000000000000000000000000000000000000000000000000000", "2026-11-01T09:00:00Z");
        registry.SetDemoTagManifest("2.0.0", "sha256:b200000000000000000000000000000000000000000000000000000000000000", "2026-11-02T09:00:00Z");
        registry.ResponseDelay = TimeSpan.FromMilliseconds(20);
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var ct = TestContext.Current.CancellationToken;

        // Two loads at the same time read each tag once.
        var loads = await Task.WhenAll(
            adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, ct),
            adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, ct));
        Assert.All(loads, load => Assert.Equal(["v1.0.0", "2.0.0", "1.0.0"], load!.Tags));
        Assert.Equal(3, ManifestReads());
        Assert.Equal(3, ConfigReads());

        registry.RequestLog.Clear();
        await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, ct);
        Assert.Equal(0, ManifestReads());
        Assert.Equal(0, ConfigReads());

        // 1.0.0 is pushed again as a new build: the push event makes it the only tag read again.
        const string rebuiltDigest = "sha256:b300000000000000000000000000000000000000000000000000000000000000";
        registry.SetDemoTagManifest("1.0.0", rebuiltDigest, "2026-12-01T09:00:00Z");
        var registryClient = _factory.CreateClient();
        registryClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        var pushRes = await registryClient.PostAsJsonAsync("/api/v1/Registry/events", new RegistryEventEnvelopeDto
        {
            Events =
            [
                new RegistryEventItemDto
                {
                    Id = "evt-push-rebuild",
                    Action = "push",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.distribution.manifest.v2+json",
                        Repository = "team-a/demo-app",
                        Tag = "1.0.0",
                        Digest = rebuiltDigest
                    },
                    Actor = new RegistryEventActorDto { Name = "ci-bot" }
                }
            ]
        }, ct);
        Assert.Equal(HttpStatusCode.OK, pushRes.StatusCode);

        registry.RequestLog.Clear();
        var afterPush = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, ct);
        Assert.Equal(["1.0.0", "v1.0.0", "2.0.0"], afterPush!.Tags);
        Assert.Equal(["GET /v2/team-a/demo-app/manifests/1.0.0"], registry.RequestLog.Where(r => r.Contains("/manifests/", StringComparison.Ordinal)));
        Assert.Equal(1, ConfigReads());

        // Refresh reads which image each tag points to again, but no image read before.
        registry.RequestLog.Clear();
        var refreshed = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl + "&refresh=true", ct);
        Assert.Equal(["1.0.0", "v1.0.0", "2.0.0"], refreshed!.Tags);
        Assert.Equal(3, ManifestReads());
        Assert.Equal(0, ConfigReads());
    }

    [Fact]
    public async Task GetTags_ListsByName_WhenThereAreTooManyTagsToReadTheirDates()
    {
        var registry = _factory.RegistryHandler;
        for (var i = RegistryRepository.MaxTagsToDate; i > 0; i--)
        {
            registry.AddDemoTag($"build-{i:D4}");
        }

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var tags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(DemoTagsUrl, TestContext.Current.CancellationToken);

        Assert.NotNull(tags);
        Assert.False(tags.SortedByDate);
        Assert.Empty(tags.TagDates);
        Assert.Equal(RegistryRepository.MaxTagsToDate + 1, tags.Tags.Count);
        Assert.Equal(["build-0001", "build-0002"], tags.Tags.Take(2));
        Assert.Equal(0, ManifestReads());
    }

    [Fact]
    public async Task ReceiveWebhookEvents_RecordsPushAndPullAuditLogs_IgnoresBlobsAndUiActor_AndInvalidatesCache()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Warm the tags cache
        var initialTags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.Equal(["v1.0.0"], initialTags!.Tags);

        // Simulate upstream push of v3.0.0 and send Docker Registry notification envelope
        _factory.RegistryHandler.AddDemoTag("v3.0.0");

        var anonymousClient = _factory.CreateClient();
        anonymousClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        var envelope = new RegistryEventEnvelopeDto
        {
            Events =
            [
                // 1. Layer blob push (should be ignored)
                new RegistryEventItemDto
                {
                    Id = "evt-blob-1",
                    Action = "push",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.image.rootfs.diff.tar.gzip",
                        Repository = "team-a/demo-app",
                        Digest = FakeDockerRegistryHandler.LayerDigest
                    },
                    Actor = new RegistryEventActorDto { Name = "ci-bot" }
                },
                // 2. Internal mobyguard-ui pull (should be ignored)
                new RegistryEventItemDto
                {
                    Id = "evt-ui-1",
                    Action = "pull",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.distribution.manifest.v2+json",
                        Repository = "team-a/demo-app",
                        Tag = "v1.0.0"
                    },
                    Actor = new RegistryEventActorDto { Name = "mobyguard-ui" }
                },
                // 3. Real manifest push by ci-bot
                new RegistryEventItemDto
                {
                    Id = "evt-push-1",
                    Action = "push",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.distribution.manifest.v2+json",
                        Repository = "team-a/demo-app",
                        Tag = "v3.0.0",
                        Digest = FakeDockerRegistryHandler.DemoDigest
                    },
                    Request = new RegistryEventRequestDto { Addr = "198.51.100.42:54321" },
                    Actor = new RegistryEventActorDto { Name = "ci-bot" }
                },
                // 4. Real manifest pull by alice over IPv6
                new RegistryEventItemDto
                {
                    Id = "evt-pull-1",
                    Action = "pull",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.oci.image.manifest.v1+json",
                        Repository = "team-a/demo-app",
                        Tag = "v3.0.0"
                    },
                    Request = new RegistryEventRequestDto { Addr = "[2001:db8::9]:41200" },
                    Actor = new RegistryEventActorDto { Name = "alice" }
                },
                // 5. Manifest pull by an existing DB user ("User") should also resolve ActorUserId
                new RegistryEventItemDto
                {
                    Id = "evt-pull-2",
                    Action = "pull",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.oci.image.manifest.v1+json",
                        Repository = "team-a/demo-app",
                        Tag = "v3.0.0"
                    },
                    Request = new RegistryEventRequestDto { Addr = "198.51.100.43:12345" },
                    Actor = new RegistryEventActorDto { Name = "User" }
                }
            ]
        };

        var webhookRes = await anonymousClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            envelope,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, webhookRes.StatusCode);

        var webhookBody = await webhookRes.Content.ReadFromJsonAsync<RegistryWebhookResultDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(webhookBody);
        Assert.Equal(3, webhookBody.ProcessedEvents);

        // Cache was automatically invalidated by the push webhook, so GetTags returns v3.0.0 immediately without ?refresh=true
        var tagsAfterPush = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app",
            TestContext.Current.CancellationToken);
        Assert.Contains("v3.0.0", tagsAfterPush!.Tags);

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        Assert.Contains(auditLogs.Data, l =>
            l.Username == "ci-bot"
            && l.Repository == "team-a/demo-app:v3.0.0"
            && l.Actions == "push"
            && l.Description == nameof(AuditLogEnums.Description.Manifest_Pushed)
            && l.ClientIp == "198.51.100.42");
        Assert.Contains(auditLogs.Data, l =>
            l.Username == "alice"
            && l.ActorUserId == null
            && l.Repository == "team-a/demo-app:v3.0.0"
            && l.Actions == "pull"
            && l.Description == nameof(AuditLogEnums.Description.Manifest_Pulled)
            && l.ClientIp == "2001:db8::9");
        Assert.Contains(auditLogs.Data, l =>
            l.Username == "User"
            && l.ActorUserId == (int)PrimaryKeys.UserTypes.User
            && l.Repository == "team-a/demo-app:v3.0.0"
            && l.Actions == "pull"
            && l.Description == nameof(AuditLogEnums.Description.Manifest_Pulled)
            && l.ClientIp == "198.51.100.43");
    }

    [Fact]
    public async Task ReceiveWebhookEvents_RejectsMissingOrInvalidSecret_WithoutWritingAuditLogs()
    {
        var envelope = BuildSinglePushEnvelope();

        var missingSecretClient = _factory.CreateClient();
        var missingRes = await missingSecretClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            envelope,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, missingRes.StatusCode);

        var wrongSecretClient = _factory.CreateClient();
        wrongSecretClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", "not-the-secret");
        var wrongRes = await wrongSecretClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            envelope,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongRes.StatusCode);

        var bearerClient = _factory.CreateClient();
        bearerClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {CustomWebApplicationFactory.WebhookSecret}");
        var bearerRes = await bearerClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            envelope,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, bearerRes.StatusCode);

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        Assert.Single(auditLogs.Data, l => l.Username == "attacker" && l.Actions == "push");
    }

    [Fact]
    public async Task ReceiveWebhookEvents_ChecksTheSecretBeforeReadingTheBody()
    {
        var client = _factory.CreateClient();

        Task<HttpResponseMessage> SendUnreadableBodyAsync() => client.PostAsync(
            "/api/v1/Registry/events",
            new StringContent("{ not json", Encoding.UTF8, "application/json"),
            TestContext.Current.CancellationToken);

        var anonymous = await SendUnreadableBodyAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        var problem = await anonymous.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidCredentials, problem!.Detail);

        client.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendUnreadableBodyAsync()).StatusCode);
    }

    [Fact]
    public async Task ReceiveWebhookEvents_ReturnsUnauthorized_WhenWebhookSecretIsNotConfigured()
    {
        await using var unconfiguredFactory = _factory.WithWebHostBuilder(builder =>
            builder.UseSetting("RegistryTokenOptions:WebhookSecret", string.Empty));

        var client = unconfiguredFactory.CreateClient();

        var noHeaderRes = await client.PostAsJsonAsync(
            "/api/v1/Registry/events",
            BuildSinglePushEnvelope(),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, noHeaderRes.StatusCode);

        client.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", "anything");
        var anyHeaderRes = await client.PostAsJsonAsync(
            "/api/v1/Registry/events",
            BuildSinglePushEnvelope(),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anyHeaderRes.StatusCode);
    }

    private static RegistryEventEnvelopeDto BuildSinglePushEnvelope() => new()
    {
        Events =
        [
            new RegistryEventItemDto
            {
                Id = "evt-push-auth",
                Action = "push",
                Target = new RegistryEventTargetDto
                {
                    MediaType = "application/vnd.oci.image.manifest.v1+json",
                    Repository = "team-a/demo-app",
                    Tag = "v9.9.9",
                    Digest = FakeDockerRegistryHandler.DemoDigest
                },
                Actor = new RegistryEventActorDto { Name = "attacker" }
            }
        ]
    };

    [Fact]
    public async Task GetManifest_MultiArchIndex_ResolvesDefaultPlatformAndSupportsPlatformSelection()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var defaultManifest = await adminClient.GetFromJsonAsync<RegistryManifestDto>(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=multi-arch",
            TestContext.Current.CancellationToken);
        Assert.NotNull(defaultManifest);
        Assert.True(defaultManifest.IsMultiArch);
        Assert.Equal("multi-arch", defaultManifest.Reference);
        Assert.Equal(FakeDockerRegistryHandler.MultiArchIndexDigest, defaultManifest.Digest);
        Assert.Equal(3, defaultManifest.Platforms.Count);

        // Runnable platforms sorted before attestation manifests
        Assert.False(defaultManifest.Platforms[0].IsAttestation);
        Assert.False(defaultManifest.Platforms[1].IsAttestation);
        Assert.True(defaultManifest.Platforms[2].IsAttestation);

        // Default resolved platform is linux/amd64 with its actual layer size (4096 bytes)
        Assert.Equal(FakeDockerRegistryHandler.DemoDigest, defaultManifest.SelectedPlatformDigest);
        Assert.Equal("amd64", defaultManifest.Architecture);
        Assert.Equal("linux", defaultManifest.Os);
        Assert.Equal(4096, defaultManifest.TotalSizeBytes);
        Assert.Single(defaultManifest.Layers);

        // Request specific platformDigest (linux/arm64)
        var arm64Manifest = await adminClient.GetFromJsonAsync<RegistryManifestDto>(
            $"/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=multi-arch&platformDigest={Uri.EscapeDataString(FakeDockerRegistryHandler.MultiArchArm64Digest)}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(arm64Manifest);
        Assert.True(arm64Manifest.IsMultiArch);
        Assert.Equal("multi-arch", arm64Manifest.Reference);
        Assert.Equal(FakeDockerRegistryHandler.MultiArchArm64Digest, arm64Manifest.SelectedPlatformDigest);
        Assert.Equal("arm64", arm64Manifest.Architecture);
        Assert.Equal("linux", arm64Manifest.Os);
        Assert.Equal(8192, arm64Manifest.TotalSizeBytes);
        Assert.Single(arm64Manifest.Layers);
        Assert.Equal(["/app/server"], arm64Manifest.Entrypoint);
        Assert.Equal(["5090/tcp"], arm64Manifest.ExposedPorts);

        // Unknown platformDigest returns 404 NotFound
        var unknownPlatformRes = await adminClient.GetAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=multi-arch&platformDigest=sha256:9999999999999999999999999999999999999999999999999999999999999999",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownPlatformRes.StatusCode);
    }

    [Fact]
    public async Task GarbageCollectionStatus_TracksDeletedManifestsAndAdminAcknowledgeResetsPendingCount()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        // Standard users cannot read GC telemetry or host CLI commands
        var forbiddenGet = await userClient.GetAsync(
            "/api/v1/Registry/garbage-collection",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenGet.StatusCode);

        var statusBefore = await adminClient.GetFromJsonAsync<RegistryGarbageCollectionStatusDto>(
            "/api/v1/Registry/garbage-collection",
            TestContext.Current.CancellationToken);
        Assert.NotNull(statusBefore);
        Assert.Equal(0, statusBefore.PendingDeletedManifestsCount);
        Assert.Null(statusBefore.LastDeletedAt);
        Assert.Null(statusBefore.LastAcknowledgedAt);
        Assert.Contains("garbage-collect", statusBefore.RecommendedCommand);

        // One command per registry generation, each with its own config path, and never --delete-untagged:
        // on registry:2 that flag deletes the platform manifests of every multi-arch image.
        Assert.Collection(
            statusBefore.Commands,
            v3 => Assert.Equal(("registry:3", true), (v3.Registry, v3.Command.EndsWith("/etc/distribution/config.yml"))),
            v2 => Assert.Equal(("registry:2", true), (v2.Registry, v2.Command.EndsWith("/etc/docker/registry/config.yml"))));
        Assert.All(statusBefore.Commands.Select(c => c.Command).Append(statusBefore.RecommendedCommand), command =>
            Assert.DoesNotContain("--delete-untagged", command));

        // Delete a manifest
        var deleteRes = await adminClient.DeleteAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);

        var statusAfterDelete = await adminClient.GetFromJsonAsync<RegistryGarbageCollectionStatusDto>(
            "/api/v1/Registry/garbage-collection",
            TestContext.Current.CancellationToken);
        Assert.NotNull(statusAfterDelete);
        Assert.Equal(1, statusAfterDelete.PendingDeletedManifestsCount);
        Assert.NotNull(statusAfterDelete.LastDeletedAt);

        // Standard user cannot acknowledge garbage collection
        var forbiddenAck = await userClient.PostAsync(
            "/api/v1/Registry/garbage-collection/acknowledge",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenAck.StatusCode);

        // Admin acknowledges garbage collection
        var ackRes = await adminClient.PostAsync(
            "/api/v1/Registry/garbage-collection/acknowledge",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, ackRes.StatusCode);

        var statusAfterAck = await ackRes.Content.ReadFromJsonAsync<RegistryGarbageCollectionStatusDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(statusAfterAck);
        Assert.Equal(0, statusAfterAck.PendingDeletedManifestsCount);
        Assert.Null(statusAfterAck.LastDeletedAt);
        Assert.NotNull(statusAfterAck.LastAcknowledgedAt);
        Assert.Equal("Admin", statusAfterAck.LastAcknowledgedBy);
    }

    [Fact]
    public async Task ReceiveWebhookEvents_RecordsDeletesMadeOutsideMobyGuard_InTheShapeTheRegistrySendsThem()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var subscription = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new SaveWebhookSubscriptionDto
            {
                Name = "Deletes",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T1/B2/S3",
                RepositoryPattern = "*",
                NotifyOnDelete = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, subscription.StatusCode);
        _factory.OutboundWebhookHandler.Reset();

        var webhookClient = _factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        const string imageDigest = "sha256:9a02d613f3a6d99870f9a9dd74a8cd2fe7cd1e61ff8d0b44381464e26b8b8d0d";

        // registry:2 and registry:3 both send these one event per request, with no media type or size:
        // `crane delete repo@digest` sends the digest, then one tag-only event per tag the image carried.
        RegistryEventItemDto DeleteEvent(string id, string requestId, string? digest = null, string? tag = null) => new()
        {
            Id = id,
            Action = "delete",
            Target = new RegistryEventTargetDto { Repository = "team-a/demo-app", Digest = digest ?? string.Empty, Tag = tag ?? string.Empty, MediaType = string.Empty },
            Request = new RegistryEventRequestDto { Id = requestId, Method = "DELETE", Addr = "198.51.100.9:40000" },
            Actor = new RegistryEventActorDto { Name = "ci-bot" }
        };

        foreach (var ev in new[]
                 {
                     DeleteEvent("evt-1", "req-digest", digest: imageDigest),
                     DeleteEvent("evt-2", "req-digest", tag: "v1.0.0"),
                     DeleteEvent("evt-3", "req-digest", tag: "latest"),
                     // registry:3 only: deleting a tag by name removes the tag and leaves the image.
                     DeleteEvent("evt-4", "req-tag", tag: "v2.0.0")
                 })
        {
            var res = await webhookClient.PostAsJsonAsync(
                "/api/v1/Registry/events",
                new RegistryEventEnvelopeDto { Events = [ev] },
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            var body = await res.Content.ReadFromJsonAsync<RegistryWebhookResultDto>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, body!.ProcessedEvents);
        }

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        var imageDelete = Assert.Single(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Manifest_Deleted));
        Assert.Equal(($"team-a/demo-app:{imageDigest}", "ci-bot", "198.51.100.9"), (imageDelete.Repository, imageDelete.Username, imageDelete.ClientIp));
        Assert.Contains(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Tag_Deleted)
                                             && l.Repository == "team-a/demo-app:v1.0.0" && l.Details.Contains(imageDigest));
        Assert.Contains(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Tag_Deleted)
                                             && l.Repository == "team-a/demo-app:latest" && l.Details.Contains(imageDigest));
        Assert.Contains(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Tag_Deleted)
                                             && l.Repository == "team-a/demo-app:v2.0.0" && l.Details.Contains("was not deleted"));

        // Only the deleted image leaves anything for garbage collection to free.
        var gc = await adminClient.GetFromJsonAsync<RegistryGarbageCollectionStatusDto>(
            "/api/v1/Registry/garbage-collection",
            TestContext.Current.CancellationToken);
        Assert.Equal(1, gc!.PendingDeletedManifestsCount);

        // One notification for the image (not one more per tag it carried) and one for the separate tag delete.
        await _factory.WaitForOutboundWebhooksAsync();
        var deliveries = _factory.OutboundWebhookHandler.ReceivedRequests;
        Assert.Equal(2, deliveries.Count);
        Assert.Contains(deliveries, d => d.Body.Contains(imageDigest));
        Assert.Contains(deliveries, d => d.Body.Contains("team-a/demo-app:v2.0.0"));
        Assert.DoesNotContain(deliveries, d => d.Body.Contains(":v1.0.0") || d.Body.Contains(":latest"));
    }

    [Fact]
    public async Task PullCounts_CountOneGetOfAnImagePerPull_InTheShapeTheRegistrySendsThem()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var registry = _factory.CreateClient();
        registry.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        _factory.RegistryHandler.AddDemoTag("Release");
        _factory.RegistryHandler.AddDemoTag("release");

        const string index = "application/vnd.oci.image.index.v1+json";
        const string manifest = "application/vnd.oci.image.manifest.v1+json";
        const string indexDigest = "sha256:1851be5b74753a355e779d6657d8958e52cdc3c96333e8d1568aa8764d6db43d";
        const string platformDigest = "sha256:9a02d613f3a6d99870f9a9dd74a8cd2fe7cd1e61ff8d0b44381464e26b8b8d0d";
        var eventNumber = 0;

        // One envelope per event, as registry:2 and registry:3 send them.
        async Task Send(string method, string mediaType, string? tag, string digest, string ip,
            string actor = "ci-bot", string userAgent = "containerd/2.1.4", string repository = "team-a/demo-app")
        {
            var res = await registry.PostAsJsonAsync("/api/v1/Registry/events", new RegistryEventEnvelopeDto
            {
                Events =
                [
                    new RegistryEventItemDto
                    {
                        Id = $"pull-{++eventNumber}",
                        Action = "pull",
                        Target = new RegistryEventTargetDto { MediaType = mediaType, Repository = repository, Tag = tag ?? string.Empty, Digest = digest },
                        Request = new RegistryEventRequestDto { Method = method, Addr = $"{ip}:{40000 + eventNumber}", UserAgent = userAgent },
                        Actor = new RegistryEventActorDto { Name = actor }
                    }
                ]
            }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        // containerd (Docker 29, Kubernetes) pulling a multi-platform tag: HEAD the tag, GET the index and the
        // platform image by digest, then layers. One pull of v1.0.0.
        await Send("HEAD", index, "v1.0.0", indexDigest, "198.51.100.1");
        await Send("GET", index, null, indexDigest, "198.51.100.1");
        await Send("GET", manifest, null, platformDigest, "198.51.100.1");
        await Send("GET", "application/octet-stream", null, "sha256:444018b91268b305464e953ed17c2a36d0ef10f23f4a621e1f12a922272a73cd", "198.51.100.1");

        // The same `docker pull` again, image already local: only the HEAD. Not a download, not counted
        // (Docker Hub counts the same way); neither are update checkers polling with HEAD.
        await Send("HEAD", index, "v1.0.0", indexDigest, "198.51.100.1");

        // A second machine pulling at the same moment is its own pull; so is Docker's classic image store, which
        // GETs the tag directly, then the platform image.
        await Send("HEAD", index, "v1.0.0", indexDigest, "198.51.100.2");
        await Send("GET", index, null, indexDigest, "198.51.100.2");
        await Send("GET", index, "v1.0.0", indexDigest, "198.51.100.3", userAgent: "docker/27.5.1");
        await Send("GET", manifest, null, platformDigest, "198.51.100.3", userAgent: "docker/27.5.1");

        // Pinned by digest: counted against the digest, which shows in the repository total but under no tag.
        await Send("HEAD", index, null, indexDigest, "198.51.100.4");
        await Send("GET", index, null, indexDigest, "198.51.100.4");
        await Send("GET", manifest, null, platformDigest, "198.51.100.4");

        // The first machine pulls another tag right after: its HEAD resolves to an image that machine just fetched
        // as a platform image, and the GET that follows is still this tag's pull. Fetching it again is not.
        await Send("HEAD", manifest, "release", platformDigest, "198.51.100.1");
        await Send("GET", manifest, null, platformDigest, "198.51.100.1");
        await Send("GET", manifest, null, platformDigest, "198.51.100.1");

        // Tags differing only by case are counted apart; MobyGuard's own reads never count.
        await Send("GET", manifest, "Release", platformDigest, "198.51.100.5");
        await Send("GET", manifest, "v1.0.0", platformDigest, "172.24.0.2", actor: "mobyguard-ui");

        // The registry resending a batch it already delivered adds nothing.
        var resent = await registry.PostAsJsonAsync("/api/v1/Registry/events", new RegistryEventEnvelopeDto
        {
            Events =
            [
                new RegistryEventItemDto
                {
                    Id = "pull-1",
                    Action = "pull",
                    Target = new RegistryEventTargetDto { MediaType = index, Repository = "team-a/demo-app", Tag = "v1.0.0", Digest = indexDigest },
                    Request = new RegistryEventRequestDto { Method = "GET", Addr = "198.51.100.9:1" },
                    Actor = new RegistryEventActorDto { Name = "ci-bot" }
                }
            ]
        }, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, resent.StatusCode);

        var tags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tags);
        Assert.Equal(6, tags.PullCount); // 3 of v1.0.0, 1 by digest, 1 each of Release and release
        Assert.NotNull(tags.LastPulledAt);
        Assert.Equal(
            [("Release", 1L), ("release", 1L), ("v1.0.0", 3L)],
            tags.TagPulls.Select(t => (t.Tag, t.PullCount)).OrderBy(t => t.Tag, StringComparer.Ordinal).ToList());

        var repositories = await adminClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories?refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(repositories);
        Assert.Equal(6, repositories.Single(r => r.Name == "team-a/demo-app").PullCount);
        Assert.Equal(0, repositories.Single(r => r.Name == "team-b/secret-app").PullCount);
    }

    [Fact]
    public async Task PullCounts_OfATag_StartAgainWhenAPushMovesItToAnotherImage_AndStayInTheRepositoryTotal()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var registry = _factory.CreateClient();
        registry.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);
        _factory.RegistryHandler.AddDemoTag("latest");
        _factory.RegistryHandler.AddDemoTag("stable");

        const string manifest = "application/vnd.oci.image.manifest.v1+json";
        const string imageA = "sha256:a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1";
        const string imageB = "sha256:b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2";
        const string imageC = "sha256:c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3";
        var eventNumber = 0;

        RegistryEventItemDto Event(string action, string tag, string digest) => new()
        {
            Id = $"move-{++eventNumber}",
            Action = action,
            Target = new RegistryEventTargetDto { MediaType = manifest, Repository = "team-a/demo-app", Tag = tag, Digest = digest },
            Request = new RegistryEventRequestDto
            {
                Method = action == "pull" ? "GET" : "PUT",
                Addr = $"198.51.100.{eventNumber}:40000",
                UserAgent = "docker/27.5.1"
            },
            Actor = new RegistryEventActorDto { Name = "ci-bot" }
        };

        async Task Send(params RegistryEventItemDto[] events)
        {
            var res = await registry.PostAsJsonAsync(
                "/api/v1/Registry/events", new RegistryEventEnvelopeDto { Events = [.. events] }, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        }

        async Task<(long Total, Dictionary<string, long> Tags)> Counts()
        {
            var tags = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
                "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true", TestContext.Current.CancellationToken);
            Assert.NotNull(tags);
            return (tags.PullCount, tags.TagPulls.ToDictionary(t => t.Tag, t => t.PullCount, StringComparer.Ordinal));
        }

        await Send(Event("push", "latest", imageA));
        await Send(Event("pull", "latest", imageA), Event("pull", "latest", imageA), Event("pull", "latest", imageA));
        Assert.Equal((3L, 3L), (await Counts() is var first ? (first.Total, first.Tags["latest"]) : default));

        // The new `latest` has not been pulled yet: the tag shows no pulls, the repository still counts the old ones.
        await Send(Event("push", "latest", imageB));
        var moved = await Counts();
        Assert.Equal(3, moved.Total);
        Assert.False(moved.Tags.ContainsKey("latest"));

        await Send(Event("pull", "latest", imageB), Event("pull", "latest", imageB));
        Assert.Equal((5L, 2L), (await Counts() is var second ? (second.Total, second.Tags["latest"]) : default));

        // Pushing the same image again, as CI does when nothing changed, keeps the count.
        await Send(Event("push", "latest", imageB));
        Assert.Equal(2, (await Counts()).Tags["latest"]);

        // One batch, in the order the registry reports it: a client still pulling the old image, then a push of
        // another one and its first pull. Only that last pull is the tag's.
        await Send(Event("pull", "latest", imageB), Event("push", "latest", imageC), Event("pull", "latest", imageC));
        Assert.Equal((7L, 1L), (await Counts() is var third ? (third.Total, third.Tags["latest"]) : default));

        // A count stored before images were told apart belongs to the image pulled next, until the tag moves.
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            db.ImagePullCounts.Add(new ImagePullCount
            {
                Repository = "team-a/demo-app", Reference = "stable", PullCount = 4, LastPulledAt = DateTime.UtcNow.AddDays(-1)
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await Send(Event("pull", "stable", imageA));
        Assert.Equal((12L, 5L), (await Counts() is var legacy ? (legacy.Total, legacy.Tags["stable"]) : default));

        await Send(Event("push", "stable", imageC));
        var afterLegacyMove = await Counts();
        Assert.Equal(12, afterLegacyMove.Total);
        Assert.False(afterLegacyMove.Tags.ContainsKey("stable"));
    }

    [Fact]
    public async Task InternalRegistryCalls_AuthenticateAsMobyGuardUi_AndWebhookIgnoresPullAndDeleteFromMobyGuardUi()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        await adminClient.GetAsync("/api/v1/Registry/repositories?refresh=true", TestContext.Current.CancellationToken);
        await adminClient.GetAsync("/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true", TestContext.Current.CancellationToken);
        await adminClient.GetAsync("/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0", TestContext.Current.CancellationToken);
        await adminClient.DeleteAsync("/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0", TestContext.Current.CancellationToken);

        Assert.NotEmpty(_factory.RegistryHandler.CapturedTokenSubjects);
        Assert.All(_factory.RegistryHandler.CapturedTokenSubjects, sub =>
            Assert.Equal("mobyguard-ui", sub));

        // Simulate Registry echoing back both a UI pull and a UI delete under actor "mobyguard-ui",
        // plus one genuine external CLI pull under actor "User".
        var webhookClient = _factory.CreateClient();
        webhookClient.DefaultRequestHeaders.Add("X-Registry-Webhook-Secret", CustomWebApplicationFactory.WebhookSecret);

        var envelope = new RegistryEventEnvelopeDto
        {
            Events =
            [
                new RegistryEventItemDto
                {
                    Id = "evt-ui-pull",
                    Action = "pull",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.distribution.manifest.v2+json",
                        Repository = "team-a/demo-app",
                        Tag = "v1.0.0"
                    },
                    Request = new RegistryEventRequestDto { Addr = "172.24.0.2:40000" },
                    Actor = new RegistryEventActorDto { Name = "mobyguard-ui" }
                },
                new RegistryEventItemDto
                {
                    Id = "evt-ui-delete",
                    Action = "delete",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.docker.distribution.manifest.v2+json",
                        Repository = "team-a/demo-app",
                        Tag = "v1.0.0"
                    },
                    Request = new RegistryEventRequestDto { Addr = "172.24.0.2:40001" },
                    Actor = new RegistryEventActorDto { Name = "mobyguard-ui" }
                },
                new RegistryEventItemDto
                {
                    Id = "evt-cli-pull",
                    Action = "pull",
                    Target = new RegistryEventTargetDto
                    {
                        MediaType = "application/vnd.oci.image.manifest.v1+json",
                        Repository = "team-a/demo-app",
                        Tag = "v2.0.0"
                    },
                    Request = new RegistryEventRequestDto { Addr = "198.51.100.77:55555" },
                    Actor = new RegistryEventActorDto { Name = "User" }
                }
            ]
        };

        var webhookRes = await webhookClient.PostAsJsonAsync(
            "/api/v1/Registry/events",
            envelope,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, webhookRes.StatusCode);

        var body = await webhookRes.Content.ReadFromJsonAsync<RegistryWebhookResultDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(body);
        Assert.Equal(1, body.ProcessedEvents);

        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.NotNull(auditLogs);
        Assert.DoesNotContain(auditLogs.Data, l => l.Username == "mobyguard-ui");
        Assert.DoesNotContain(auditLogs.Data, l => l.ClientIp == "172.24.0.2");
        Assert.Single(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Manifest_Deleted));
        Assert.Contains(auditLogs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Manifest_Pulled)
            && l.Username == "User"
            && l.ActorUserId == (int)PrimaryKeys.UserTypes.User
            && l.Repository == "team-a/demo-app:v2.0.0"
            && l.ClientIp == "198.51.100.77");
    }

    [Fact]
    public async Task RegistryEndpoints_RejectPathTraversalAndInvalidReferences_WithoutCallingUpstream()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnlyOnTeamAAsync(adminClient);

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        _factory.RegistryHandler.Reset();

        var traversalRepos = new[]
        {
            "team-a/../../metrics#",
            "team-a/../team-b/secret-app",
            "team-a/demo-app?foo=bar",
            "team-a/demo-app#frag",
            "team-a/*",
            "Team-A/UpperCase"
        };

        foreach (var badRepo in traversalRepos)
        {
            var encodedRepo = Uri.EscapeDataString(badRepo);

            var tagsRes = await userClient.GetAsync(
                $"/api/v1/Registry/tags?repositoryName={encodedRepo}",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, tagsRes.StatusCode);

            var manifestRes = await userClient.GetAsync(
                $"/api/v1/Registry/manifest?repositoryName={encodedRepo}&reference=v1.0.0",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, manifestRes.StatusCode);

            var deleteRes = await adminClient.DeleteAsync(
                $"/api/v1/Registry/manifest?repositoryName={encodedRepo}&reference=v1.0.0",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deleteRes.StatusCode);
        }

        // Invalid references and platform digests must also be rejected before calling upstream.
        foreach (var badRef in new[] { "../other", "..", "v1?x=1", "v1#frag", "sha256:short" })
        {
            var encodedRef = Uri.EscapeDataString(badRef);

            var manifestRes = await adminClient.GetAsync(
                $"/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference={encodedRef}",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, manifestRes.StatusCode);

            var deleteRes = await adminClient.DeleteAsync(
                $"/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference={encodedRef}",
                TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, deleteRes.StatusCode);
        }

        var badPlatformRes = await adminClient.GetAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=multi-arch&platformDigest=" + Uri.EscapeDataString("../evil"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badPlatformRes.StatusCode);

        // Verify zero upstream requests were ever dispatched.
        Assert.Equal(0, _factory.RegistryHandler.TagsRequestCount);
        Assert.Equal(0, _factory.RegistryHandler.CatalogRequestCount);
        Assert.Empty(_factory.RegistryHandler.CapturedTokenSubjects);
    }

    [Fact]
    public async Task RegistryCatalogAndTags_HonorWildcardUserAndMultiRepoPolicy()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Single wildcard-user policy ("use*" matches seeded "User") spanning both repositories
        var policyRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UsernamePattern = "use*",
                RepositoryPatterns = ["team-a/demo-app", "team-b/secret-app"],
                CanPull = true,
                CanPush = false,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);
        policyRes.EnsureSuccessStatusCode();

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        var repos = await userClient.GetFromJsonAsync<List<RegistryRepositoryDto>>(
            "/api/v1/Registry/repositories",
            TestContext.Current.CancellationToken);
        Assert.NotNull(repos);
        Assert.Equal(2, repos.Count);

        var myPerms = await userClient.GetFromJsonAsync<List<RepositoryPermissionDto>>(
            "/api/v1/RepositoryPermission/me",
            TestContext.Current.CancellationToken);
        Assert.NotNull(myPerms);
        Assert.Single(myPerms);
        Assert.True(myPerms[0].IsWildcardUser);
        Assert.Equal(["team-a/demo-app", "team-b/secret-app"], myPerms[0].RepositoryPatterns);
    }
}

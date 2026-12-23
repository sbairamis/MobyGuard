using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.RetentionPolicyDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Configuration;
using MobyGuard.Global;
using MobyGuard.Helpers;
using MobyGuard.Pagination;
using MobyGuard.Services;

namespace MobyGuard.Tests;

public class RetentionPolicyTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public RetentionPolicyTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task CrudAndValidation_EnforcesAdminOnly_PatternAndRuleConstraints()
    {
        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        var forbiddenGet = await userClient.GetAsync("/api/v1/RetentionPolicy", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, forbiddenGet.StatusCode);

        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // 1. Missing both KeepLastCount and MaxAgeDays -> 400 BadRequest
        var noRuleRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "Invalid No Rule",
                RepositoryPattern = "*",
                KeepLastCount = null,
                MaxAgeDays = null
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, noRuleRes.StatusCode);
        var noRuleProblem = await noRuleRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidRetentionPolicyRule, noRuleProblem!.Detail);

        // 2. Invalid repository pattern -> 400 BadRequest
        var badPatternRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "Bad Pattern Policy",
                RepositoryPattern = "INVALID//PATTERN**",
                KeepLastCount = 5
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badPatternRes.StatusCode);
        var badPatternProblem = await badPatternRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidRepositoryPattern, badPatternProblem!.Detail);

        // 3. Valid creation -> 201 Created
        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "Team-A CI Retention",
                RepositoryPattern = "team-a/*",
                KeepLastCount = 2,
                MaxAgeDays = 30,
                ProtectedTagPatterns = "latest, v*",
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<RetentionPolicyDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal("Team-A CI Retention", created.Name);
        Assert.Equal("team-a/*", created.RepositoryPattern);
        Assert.Equal(2, created.KeepLastCount);
        Assert.Equal(30, created.MaxAgeDays);
        Assert.Equal("latest,v*", created.ProtectedTagPatterns);

        // 4. Duplicate policy name -> 409 Conflict
        var dupRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "team-a ci retention",
                RepositoryPattern = "*",
                KeepLastCount = 5
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, dupRes.StatusCode);

        // 5. Update policy -> 204 NoContent
        var updateRes = await adminClient.PutAsJsonAsync(
            $"/api/v1/RetentionPolicy/{created.Id}",
            new SaveRetentionPolicyDto
            {
                Name = "Team-A Updated Policy",
                RepositoryPattern = "team-a/*",
                KeepLastCount = 3,
                MaxAgeDays = null,
                ProtectedTagPatterns = "latest",
                IsEnabled = false
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, updateRes.StatusCode);

        var list = await adminClient.GetFromJsonAsync<List<RetentionPolicyDto>>(
            "/api/v1/RetentionPolicy",
            TestContext.Current.CancellationToken);
        Assert.NotNull(list);
        Assert.Single(list);
        Assert.Equal("Team-A Updated Policy", list[0].Name);
        Assert.Equal(3, list[0].KeepLastCount);
        Assert.Null(list[0].MaxAgeDays);
        Assert.False(list[0].IsEnabled);

        // 6. Delete policy -> 204 NoContent
        var deleteRes = await adminClient.DeleteAsync(
            $"/api/v1/RetentionPolicy/{created.Id}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);

        var logs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=20",
            TestContext.Current.CancellationToken);
        Assert.NotNull(logs);

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Created)
            && l.Username == "Admin"
            && l.Target == "Team-A CI Retention"
            && l.Repository == "team-a/*");

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Updated)
            && l.Username == "Admin"
            && l.Target == "Team-A Updated Policy");

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Deleted)
            && l.Username == "Admin"
            && l.Target == "Team-A Updated Policy");
    }

    [Fact]
    public async Task RepositoryPatterns_SeveralCanBeGiven_AreStoredSorted_AndARunCoversEachOfThem()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Commas or semicolons separate patterns; case and repeats do not matter.
        var oneTeam = await CreatePolicyAsync(
            adminClient, "One team", keepLastCount: 1, repositoryPattern: "team-a/demo-app; OPS/*, team-a/demo-app");
        Assert.Equal("ops/*,team-a/demo-app", oneTeam.RepositoryPattern);
        Assert.Equal(1, (await RunPolicyAsync(adminClient, oneTeam.Id, dryRun: true)).MatchedRepositoriesCount);

        var bothTeams = await CreatePolicyAsync(
            adminClient, "Both teams", keepLastCount: 1, repositoryPattern: "team-b/*,team-a/demo-app");
        Assert.Equal(2, (await RunPolicyAsync(adminClient, bothTeams.Id, dryRun: true)).MatchedRepositoriesCount);

        // One invalid pattern rejects the whole list.
        var badRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto { Name = "One bad pattern", RepositoryPattern = "team-a/demo-app, team a/web", KeepLastCount = 1 },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
        var badProblem = await badRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidRepositoryPattern, badProblem!.Detail);
    }

    [Fact]
    public async Task ExecutePolicy_DryRunAndLive_EnforcesProtectedTags_KeepLastCount_AndSharedDigestSafety()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Seed tags in team-a/demo-app:
        // - v1.0.0 (already present, digest = DemoDigest, protected by "v*")
        // - build-shared (old build that shares DemoDigest with v1.0.0 -> must be SkippedSharedDigest!)
        // - build-3 (newest non-protected build -> Kept because KeepLastCount = 1)
        // - build-2 (older non-protected build with unique digest -> Deleted!)
        // - build-1 (oldest non-protected build with unique digest -> Deleted!)
        const string digestBuild3 = "sha256:b333333333333333333333333333333333333333333333333333333333333333";
        const string digestBuild2 = "sha256:b222222222222222222222222222222222222222222222222222222222222222";
        const string digestBuild1 = "sha256:b111111111111111111111111111111111111111111111111111111111111111";

        _factory.RegistryHandler.SetDemoTagManifest("build-3", digestBuild3, "2026-11-14T15:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-2", digestBuild2, "2026-11-12T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-1", digestBuild1, "2026-11-10T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-shared", FakeDockerRegistryHandler.DemoDigest, "2026-11-01T10:00:00Z");

        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "Keep Newest Build Only",
                RepositoryPattern = "team-a/*",
                KeepLastCount = 1,
                MaxAgeDays = null,
                ProtectedTagPatterns = "latest,v*",
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        createRes.EnsureSuccessStatusCode();
        var policy = await createRes.Content.ReadFromJsonAsync<RetentionPolicyDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(policy);

        // 1. Dry-run preview: should NOT delete anything in upstream registry
        var dryReport = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
        Assert.True(dryReport.DryRun);
        Assert.Equal(1, dryReport.MatchedRepositoriesCount);
        Assert.Equal(5, dryReport.EvaluatedTagsCount);
        Assert.Equal(1, dryReport.ProtectedTagsCount); // v1.0.0
        Assert.Equal(2, dryReport.DeletedTagsCount); // build-2, build-1
        Assert.Equal(2, dryReport.DeletedDigestsCount);
        Assert.Equal(1, dryReport.SkippedSharedDigestTagsCount); // build-shared shares DemoDigest with v1.0.0

        // Verify all 5 tags still exist after dry-run
        var tagsAfterDryRun = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsAfterDryRun);
        Assert.Equal(5, tagsAfterDryRun.Tags.Count);

        // 2. Live execution: deletes build-2 and build-1, keeps v1.0.0, build-3, and build-shared (since its digest is shared with v1.0.0)
        var liveReport = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.False(liveReport.DryRun);
        Assert.Equal(2, liveReport.DeletedTagsCount);
        Assert.Equal(2, liveReport.DeletedDigestsCount);
        Assert.Equal(1, liveReport.SkippedSharedDigestTagsCount);
        Assert.NotEmpty(_factory.RegistryHandler.CapturedTokenSubjects);
        Assert.All(_factory.RegistryHandler.CapturedTokenSubjects, sub =>
            Assert.Equal("mobyguard-ui", sub));

        var tagsAfterLiveRun = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsAfterLiveRun);
        Assert.Contains("v1.0.0", tagsAfterLiveRun.Tags);
        Assert.Contains("build-3", tagsAfterLiveRun.Tags);
        Assert.DoesNotContain("build-2", tagsAfterLiveRun.Tags);
        Assert.DoesNotContain("build-1", tagsAfterLiveRun.Tags);

        // Verify policy metadata updated with LastRunAt and LastDeletedTagsCount
        var updatedPolicy = await adminClient.GetFromJsonAsync<RetentionPolicyDto>(
            $"/api/v1/RetentionPolicy/{policy.Id}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(updatedPolicy);
        Assert.NotNull(updatedPolicy.LastRunAt);
        Assert.Equal(2, updatedPolicy.LastDeletedTagsCount);
    }

    [Fact]
    public async Task ExecutePolicy_WhenAProtectedTagCannotBeRead_LeavesTheRepositoryUntouched()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // v1.0.0 is protected and shares DemoDigest with the old build-shared tag. If v1.0.0 cannot be read,
        // the shared-digest guard does not know about it; deleting build-shared's digest would also delete v1.0.0.
        _factory.RegistryHandler.SetDemoTagManifest("build-shared", FakeDockerRegistryHandler.DemoDigest, "2026-11-01T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:d111111111111111111111111111111111111111111111111111111111111111", "2026-11-14T10:00:00Z");
        _factory.RegistryHandler.FailRequests(path => path == "/v2/team-a/demo-app/manifests/v1.0.0", HttpMethod.Get);

        var policy = await CreatePolicyAsync(adminClient, "Fail Closed Manifest", keepLastCount: 1, protectedTagPatterns: "v*");
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal(1, report.SkippedRepositoriesCount);
        Assert.Equal(0, report.DeletedTagsCount);
        Assert.Equal(0, report.DeletedDigestsCount);
        var error = Assert.Single(report.Items, i => i.Action == "Error");
        Assert.Equal("v1.0.0", error.Tag);

        _factory.RegistryHandler.ClearFaults();
        var tags = await GetTagsAsync(adminClient);
        Assert.Contains("v1.0.0", tags);
        Assert.Contains("build-shared", tags);
        Assert.Contains("build-new", tags);
    }

    [Fact]
    public async Task ExecutePolicy_KeepsAPlatformImageThatAKeptMultiPlatformTagConsistsOf()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // v1.0.0 points straight at the linux/amd64 image of multi-arch, as CI does when it tags each platform.
        _factory.RegistryHandler.AddDemoTag("multi-arch");
        var policy = await CreatePolicyAsync(adminClient, "Multi Platform", maxAgeDays: 7, protectedTagPatterns: "multi-arch");

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal(0, report.DeletedDigestsCount);
        var item = Assert.Single(report.Items, i => i.Tag == "v1.0.0");
        Assert.Equal(("SkippedSharedDigest", "Part of multi-platform tag 'multi-arch', which is kept"), (item.Action, item.Reason));
        Assert.DoesNotContain(_factory.RegistryHandler.RequestLog, r => r.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecutePolicy_KeepsAPlatformImageUsedThroughANestedIndex_AndDeletesNothingWhenThatIndexCannotBeRead()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        const string outerDigest = "sha256:c111111111111111111111111111111111111111111111111111111111111111";
        const string innerDigest = "sha256:c222222222222222222222222222222222222222222222222222222222222222";
        _factory.RegistryHandler.SetRawDemoManifest(outerDigest, IndexMediaType, IndexOf(IndexMediaType, innerDigest), tag: "bundle");
        _factory.RegistryHandler.SetRawDemoManifest(
            innerDigest, IndexMediaType, IndexOf("application/vnd.oci.image.manifest.v1+json", FakeDockerRegistryHandler.DemoDigest));
        var policy = await CreatePolicyAsync(adminClient, "Nested Index", maxAgeDays: 7, protectedTagPatterns: "bundle");

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal("SkippedSharedDigest", Assert.Single(report.Items, i => i.Tag == "v1.0.0").Action);

        _factory.RegistryHandler.FailRequests(path => path.EndsWith(innerDigest, StringComparison.Ordinal));
        report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(1, report.SkippedRepositoriesCount);
        Assert.DoesNotContain(_factory.RegistryHandler.RequestLog, r => r.StartsWith("DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOversizedImageConfig_IsNotRead_AndMakesRetentionSkipTheRepository()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var padding = new string('x', RegistryProtocol.MaxImageConfigBytes);
        _factory.RegistryHandler.SetRawResponse(
            $"/v2/team-a/demo-app/blobs/{FakeDockerRegistryHandler.ConfigDigest}",
            $$"""{ "architecture": "amd64", "os": "linux", "created": "2026-01-01T00:00:00Z", "padding": "{{padding}}" }""");
        var policy = await CreatePolicyAsync(adminClient, "Oversized Config", maxAgeDays: 7);

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal((1, 0), (report.SkippedRepositoriesCount, report.DeletedDigestsCount));
        Assert.Contains("too large", Assert.Single(report.Items, i => i.Tag == "v1.0.0").Reason);

        // The dashboard still shows the image, without the details that only the config has.
        var manifest = await adminClient.GetFromJsonAsync<RegistryManifestDto>(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=v1.0.0",
            TestContext.Current.CancellationToken);
        Assert.Single(manifest!.Layers);
        Assert.Null(manifest.CreatedAt);
    }

    /// <summary>Half of a surrogate pair: valid JSON, but reading it as text fails.</summary>
    private const string UnreadableText = @"\ud800aaaaaaaa";

    [Fact]
    public async Task AnImageWithAnUnreadableDate_IsKept_AndDoesNotStopTheRun()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        _factory.RegistryHandler.SetDemoTagManifest("malformed", "sha256:d111111111111111111111111111111111111111111111111111111111111111", UnreadableText);
        var policy = await CreatePolicyAsync(adminClient, "Unreadable Date", maxAgeDays: 7);

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal("Kept", Assert.Single(report.Items, i => i.Tag == "malformed").Action);
        Assert.Equal("Deleted", Assert.Single(report.Items, i => i.Tag == "v1.0.0").Action);
    }

    [Fact]
    public async Task AnUnreadableManifestOrTagList_SkipsOnlyItsRepository()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Sorts before team-a/demo-app. Its tag list fails in a way the scan does not expect.
        _factory.RegistryHandler.AddRepository("team-a/broken");
        _factory.RegistryHandler.SetRawResponse("/v2/team-a/broken/tags/list", """{ "name": "team-a/broken", "tags": [1] }""");
        var policy = await CreatePolicyAsync(adminClient, "Unreadable Content", maxAgeDays: 7);

        var dryRun = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
        Assert.Equal(1, dryRun.SkippedRepositoriesCount);
        Assert.Equal("Error", Assert.Single(dryRun.Items, i => i.Repository == "team-a/broken").Action);
        Assert.Equal("WouldDelete", Assert.Single(dryRun.Items, i => i.Tag == "v1.0.0").Action);

        // A manifest that cannot be read may be an index whose images must be kept, so nothing is deleted here.
        _factory.RegistryHandler.SetRawDemoManifest(
            "sha256:d222222222222222222222222222222222222222222222222222222222222222",
            IndexMediaType,
            $$"""{ "{{UnreadableText}}": 1, "schemaVersion": 2 }""",
            tag: "malformed");

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal((2, 0), (report.SkippedRepositoriesCount, report.DeletedDigestsCount));
        Assert.Contains("invalid content", Assert.Single(report.Items, i => i.Tag == "malformed").Reason);
    }

    private const string IndexMediaType = "application/vnd.oci.image.index.v1+json";

    private static string IndexOf(string entryMediaType, string entryDigest) => $$"""
        {
          "schemaVersion": 2,
          "mediaType": "{{IndexMediaType}}",
          "manifests": [{ "mediaType": "{{entryMediaType}}", "size": 512, "digest": "{{entryDigest}}" }]
        }
        """;

    [Fact]
    public async Task ExecutePolicy_WhenAnImageConfigCannotBeRead_DoesNotTreatTheImageAsOldest()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // A failed config fetch used to leave CreatedAt empty, which sorted the newest image last and deleted it.
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:d222222222222222222222222222222222222222222222222222222222222222", "2026-11-14T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-old", "sha256:d333333333333333333333333333333333333333333333333333333333333333", "2026-11-01T10:00:00Z");
        var newConfigPath = $"/v2/team-a/demo-app/blobs/{_factory.RegistryHandler.GetConfigDigest("build-new")}";
        _factory.RegistryHandler.FailRequests(path => path == newConfigPath);

        var policy = await CreatePolicyAsync(adminClient, "Fail Closed Config", keepLastCount: 1, protectedTagPatterns: "v*");
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal(1, report.SkippedRepositoriesCount);
        Assert.Equal(0, report.DeletedTagsCount);
        Assert.Contains(report.Items, i => i.Action == "Error" && i.Tag == "build-new");

        _factory.RegistryHandler.ClearFaults();
        var tags = await GetTagsAsync(adminClient);
        Assert.Contains("build-new", tags);
        Assert.Contains("build-old", tags);
    }

    [Fact]
    public async Task ExecutePolicy_ReportsTagListingAndDeleteFailures_InsteadOfHidingThem()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        const string doomedDigest = "sha256:d444444444444444444444444444444444444444444444444444444444444444";
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:d555555555555555555555555555555555555555555555555555555555555555", "2026-11-14T10:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("build-old", doomedDigest, "2026-11-01T10:00:00Z");
        var policy = await CreatePolicyAsync(adminClient, "Report Failures", keepLastCount: 1, protectedTagPatterns: "v*");

        _factory.RegistryHandler.FailRequests(path => path == "/v2/team-a/demo-app/tags/list");
        var listingReport = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(1, listingReport.SkippedRepositoriesCount);
        Assert.Contains(listingReport.Items, i => i.Action == "Error" && i.Repository == "team-a/demo-app" && i.Tag == string.Empty);
        _factory.RegistryHandler.ClearFaults();

        _factory.RegistryHandler.FailRequests(path => path.EndsWith($"/manifests/{doomedDigest}"), HttpMethod.Delete);
        var deleteReport = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(0, deleteReport.SkippedRepositoriesCount);
        Assert.Equal(1, deleteReport.FailedDeletionsCount);
        Assert.Equal(0, deleteReport.DeletedTagsCount);
        Assert.Contains(deleteReport.Items, i => i.Action == "Error" && i.Tag == "build-old");
        _factory.RegistryHandler.ClearFaults();

        Assert.Contains("build-old", await GetTagsAsync(adminClient));
    }

    [Theory]
    // keepLast, maxAgeDays, index (0 = newest), ageDays (null = unknown), expected
    [InlineData(2, null, 1, 400, false)]
    [InlineData(2, null, 2, 1, true)]
    [InlineData(null, 30, 0, 31, true)]
    [InlineData(null, 30, 0, 29, false)]
    [InlineData(null, 30, 5, null, false)]
    [InlineData(2, 30, 0, 400, false)] // newest N are a floor: never cut by Max Age
    [InlineData(2, 30, 1, 400, false)]
    [InlineData(2, 30, 2, 400, true)]
    [InlineData(2, 30, 2, 10, false)] // beyond N but still recent
    public void EvaluateExpiry_RequiresEveryConfiguredRuleToAgree(int? keepLast, int? maxAgeDays, int index, int? ageDays, bool expected)
    {
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var policy = new RetentionPolicy { Name = "t", KeepLastCount = keepLast, MaxAgeDays = maxAgeDays };
        DateTime? createdAt = ageDays.HasValue ? now.AddDays(-ageDays.Value) : null;

        var (expired, _) = MobyGuard.Helpers.RetentionRules.EvaluateExpiry(policy, index, createdAt, now);

        Assert.Equal(expected, expired);
    }

    [Fact]
    public async Task ExecutePolicy_WithKeepLastAndMaxAge_NeverDeletesTheNewestN()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // A repository that stopped receiving pushes: every tag is older than Max Age.
        _factory.RegistryHandler.SetDemoTagManifest("build-a", "sha256:e111111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(62));
        _factory.RegistryHandler.SetDemoTagManifest("build-b", "sha256:e222222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(61));
        _factory.RegistryHandler.SetDemoTagManifest("build-c", "sha256:e333333333333333333333333333333333333333333333333333333333333333", DaysAgoIso(60));

        var policy = await CreatePolicyAsync(adminClient, "Keep Floor", keepLastCount: 2, maxAgeDays: 30, protectedTagPatterns: "v*");
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal(1, report.DeletedTagsCount);
        var tags = await GetTagsAsync(adminClient);
        Assert.DoesNotContain("build-a", tags);
        Assert.Contains("build-b", tags);
        Assert.Contains("build-c", tags);
    }

    [Fact]
    public async Task ExecutePolicy_NeverDeletesImagesWithUnknownOrPlaceholderCreationDates()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        _factory.RegistryHandler.SetDemoTagManifest("jib-build", "sha256:f111111111111111111111111111111111111111111111111111111111111111", "1970-01-01T00:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("buildpack", "sha256:f222222222222222222222222222222222222222222222222222222222222222", "1980-01-01T00:00:01Z");
        _factory.RegistryHandler.SetDemoTagManifest("no-date", "sha256:f333333333333333333333333333333333333333333333333333333333333333", string.Empty);
        _factory.RegistryHandler.SetDemoTagManifest("fresh", "sha256:f444444444444444444444444444444444444444444444444444444444444444", DaysAgoIso(1));
        _factory.RegistryHandler.SetDemoTagManifest("stale", "sha256:f555555555555555555555555555555555555555555555555555555555555555", DaysAgoIso(90));

        var maxAge = await CreatePolicyAsync(adminClient, "Max Age Unknown Dates", maxAgeDays: 30, protectedTagPatterns: "v*");
        var ageReport = await RunPolicyAsync(adminClient, maxAge.Id, dryRun: true);
        Assert.Equal(["stale"], ageReport.Items.Where(i => i.Action == "WouldDelete").Select(i => i.Tag));

        // Keep Last ranks only dated images; placeholders neither take a slot nor get pushed out of one.
        var keepLast = await CreatePolicyAsync(adminClient, "Keep Last Unknown Dates", keepLastCount: 1, protectedTagPatterns: "v*");
        var keepReport = await RunPolicyAsync(adminClient, keepLast.Id, dryRun: false);
        Assert.Equal(["stale"], keepReport.Items.Where(i => i.Action == "Deleted").Select(i => i.Tag));

        var tags = await GetTagsAsync(adminClient);
        Assert.Contains("jib-build", tags);
        Assert.Contains("buildpack", tags);
        Assert.Contains("no-date", tags);
        Assert.Contains("fresh", tags);
        Assert.DoesNotContain("stale", tags);
    }

    [Fact]
    public async Task ExecutePolicy_KeepLastCountsImages_NotTagsPointingAtTheSameImage()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Typical semver tagging: every release image carries two tags.
        const string image13 = "sha256:a131313131313131313131313131313131313131313131313131313131313131";
        const string image12 = "sha256:a121212121212121212121212121212121212121212121212121212121212121";
        const string image11 = "sha256:a111111111111111111111111111111111111111111111111111111111111111";
        foreach (var (digest, tags, age) in new[]
                 {
                     (image13, new[] { "1.3.0", "1.3" }, 3),
                     (image12, new[] { "1.2.0", "1.2" }, 6),
                     (image11, new[] { "1.1.0", "1.1" }, 9)
                 })
        {
            foreach (var tag in tags)
            {
                _factory.RegistryHandler.SetDemoTagManifest(tag, digest, DaysAgoIso(age));
            }
        }

        var policy = await CreatePolicyAsync(adminClient, "Keep Two Releases", keepLastCount: 2, protectedTagPatterns: "v*");
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);

        Assert.Equal(1, report.DeletedDigestsCount);
        Assert.Equal(2, report.DeletedTagsCount);
        Assert.Equal(0, report.SkippedSharedDigestTagsCount);

        var remaining = await GetTagsAsync(adminClient);
        Assert.Equal(["1.2", "1.2.0", "1.3", "1.3.0", "v1.0.0"], remaining.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TagCounting_KeepsTheNewestReleases_AndDeletesReleaseCandidatesAndOlderReleases()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // Beside the default v1.0.0, built on 2026-11-14: two newer releases, and release candidates newer than both.
        _factory.RegistryHandler.SetDemoTagManifest("v1.1.0", "sha256:d111111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(20));
        _factory.RegistryHandler.SetDemoTagManifest("v1.2.0.rc.1", "sha256:d222222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(12));
        _factory.RegistryHandler.SetDemoTagManifest("v1.2.0", "sha256:d333333333333333333333333333333333333333333333333333333333333333", DaysAgoIso(10));
        _factory.RegistryHandler.SetDemoTagManifest("v1.3.0.rc.1", "sha256:d444444444444444444444444444444444444444444444444444444444444444", DaysAgoIso(3));
        _factory.RegistryHandler.SetDemoTagManifest("v1.3.0.rc.2", "sha256:d555555555555555555555555555555555555555555555555555555555555555", DaysAgoIso(2));

        var policy = await CreatePolicyAsync(adminClient, "Releases Only", keepLastCount: 2, countedTagPatterns: "v*", uncountedTagPatterns: "*.rc.*");
        Assert.Equal(("v*", "*.rc.*"), (policy.CountedTagPatterns, policy.UncountedTagPatterns));

        var preview = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
        Assert.Equal(
            ["v1.0.0", "v1.2.0.rc.1", "v1.3.0.rc.1", "v1.3.0.rc.2"],
            preview.Items.Where(i => i.Action == "WouldDelete").Select(i => i.Tag).Order(StringComparer.Ordinal));
        Assert.Contains(preview.Items, i => i.Tag == "v1.3.0.rc.2" && i.Reason == "Not counted toward the newest 2 (tag matches '*.rc.*')");
        Assert.Contains(preview.Items, i => i.Tag == "v1.0.0" && i.Reason == "Beyond the newest 2 counted image(s)");
        Assert.Contains(preview.Items, i => i.Tag == "v1.2.0" && i.Action == "Kept" && i.Reason == "Among the newest 2 counted image(s)");

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(4, report.DeletedDigestsCount);
        Assert.Equal(["v1.1.0", "v1.2.0"], (await GetTagsAsync(adminClient)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task TagCounting_IsValidated_StoredNormalized_AndAudited()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        async Task<string?> RejectionOf(SaveRetentionPolicyDto dto)
        {
            var res = await adminClient.PostAsJsonAsync("/api/v1/RetentionPolicy", dto, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
            var problem = await res.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
            return problem?.Detail;
        }

        Assert.Equal(ResponseMessages.InvalidCountedTagPattern, await RejectionOf(
            new SaveRetentionPolicyDto { Name = "Regex", RepositoryPattern = "team-a/*", KeepLastCount = 5, CountedTagPatterns = "^v[0-9]+" }));
        Assert.Equal(ResponseMessages.InvalidCountedTagPattern, await RejectionOf(
            new SaveRetentionPolicyDto { Name = "Slash", RepositoryPattern = "team-a/*", KeepLastCount = 5, UncountedTagPatterns = "rc/*" }));

        // Only Keep the newest counts tags: next to Delete after alone the patterns would do nothing.
        Assert.Equal(ResponseMessages.TagCountingNeedsKeepLast, await RejectionOf(
            new SaveRetentionPolicyDto { Name = "Age Only", RepositoryPattern = "team-a/*", MaxAgeDays = 30, UncountedTagPatterns = "*.rc.*" }));

        var plain = await CreatePolicyAsync(adminClient, "Plain", keepLastCount: 3);
        Assert.Equal((string.Empty, string.Empty), (plain.CountedTagPatterns, plain.UncountedTagPatterns));

        var policy = await CreatePolicyAsync(adminClient, "Counted Releases", keepLastCount: 5, countedTagPatterns: " v*  release-* ", uncountedTagPatterns: "*.rc.*;*-rc*");
        Assert.Equal(("v*,release-*", "*.rc.*,*-rc*"), (policy.CountedTagPatterns, policy.UncountedTagPatterns));

        var update = await adminClient.PutAsJsonAsync(
            $"/api/v1/RetentionPolicy/{policy.Id}",
            new SaveRetentionPolicyDto { Name = "Counted Releases", RepositoryPattern = "team-a/*", KeepLastCount = 5, CountedTagPatterns = "v*", ProtectedTagPatterns = "" },
            TestContext.Current.CancellationToken);
        update.EnsureSuccessStatusCode();
        var updated = await adminClient.GetFromJsonAsync<RetentionPolicyDto>($"/api/v1/RetentionPolicy/{policy.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(("v*", string.Empty), (updated!.CountedTagPatterns, updated.UncountedTagPatterns));

        var logs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=20",
            TestContext.Current.CancellationToken);
        Assert.NotNull(logs);
        var created = Assert.Single(logs.Data, l => l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Created) && l.Target == "Counted Releases");
        Assert.Contains("keepLast: 5; countedTags: v*,release-*; uncountedTags: *.rc.*,*-rc*; maxAgeDays: —", created.Details);
        Assert.Contains(logs.Data, l => l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Created)
                                        && l.Target == "Plain" && !l.Details.Contains("countedTags"));
        var changed = Assert.Single(logs.Data, l => l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Updated));
        Assert.Equal("countedTags: v*,release-* → v*; uncountedTags: *.rc.*,*-rc* → —", changed.Details);
    }

    [Theory]
    [InlineData("latest prod*", new[] { "latest", "prod*" })]
    [InlineData("latest;v*\nrelease-?", new[] { "latest", "v*", "release-?" })]
    [InlineData(" , latest,,\tLATEST ", new[] { "latest" })]
    [InlineData("", new string[0])]
    public void ParseTagPatterns_AcceptsCommasSemicolonsAndWhitespace(string raw, string[] expected)
    {
        Assert.Equal(expected, MobyGuard.Helpers.RetentionRules.ParseTagPatterns(raw));
    }

    [Fact]
    public async Task ProtectedPatterns_SpaceSeparatedListProtectsEachPattern_AndUnmatchablePatternsAreRejected()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var regexLike = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto { Name = "Regex Pattern", RepositoryPattern = "team-a/*", KeepLastCount = 1, ProtectedTagPatterns = "^v[0-9]+$" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, regexLike.StatusCode);
        var problem = await regexLike.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidProtectedTagPattern, problem!.Detail);

        _factory.RegistryHandler.SetDemoTagManifest("prod-2026", "sha256:9a11111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(300));
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:9a22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(1));

        var policy = await CreatePolicyAsync(adminClient, "Space Separated", keepLastCount: 1, protectedTagPatterns: "prod*  v*");
        Assert.Equal("prod*,v*", policy.ProtectedTagPatterns);

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(0, report.DeletedTagsCount);
        Assert.Contains("prod-2026", await GetTagsAsync(adminClient));
    }

    [Fact]
    public async Task ExecutePolicy_FetchesEachImageConfigOnce_HoweverManyTagsShareIt()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        const string imageA = "sha256:ab11111111111111111111111111111111111111111111111111111111111111";
        const string imageB = "sha256:ab22222222222222222222222222222222222222222222222222222222222222";
        foreach (var tag in new[] { "a-1", "a-2", "a-3" })
        {
            _factory.RegistryHandler.SetDemoTagManifest(tag, imageA, DaysAgoIso(2));
        }

        foreach (var tag in new[] { "b-1", "b-2", "b-3" })
        {
            _factory.RegistryHandler.SetDemoTagManifest(tag, imageB, DaysAgoIso(5));
        }

        var policy = await CreatePolicyAsync(adminClient, "Request Budget", keepLastCount: 5, protectedTagPatterns: "v*");
        _factory.RegistryHandler.RequestLog.Clear();

        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);

        Assert.Equal(7, report.EvaluatedTagsCount);
        var manifestGets = _factory.RegistryHandler.RequestLog.Count(r => r.StartsWith("GET /v2/team-a/demo-app/manifests/"));
        var blobGets = _factory.RegistryHandler.RequestLog.Count(r => r.StartsWith("GET /v2/team-a/demo-app/blobs/"));
        Assert.Equal(7, manifestGets); // one per tag
        Assert.Equal(3, blobGets); // one config per image: DemoDigest (v1.0.0), imageA, imageB
    }

    [Fact]
    public async Task TagsDifferingOnlyByCase_AreListedAndEvaluatedSeparately()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        _factory.RegistryHandler.SetDemoTagManifest("release", "sha256:ca11111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(1));
        _factory.RegistryHandler.SetDemoTagManifest("Release", "sha256:ca22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(40));

        var tags = await GetTagsAsync(adminClient);
        Assert.Contains("release", tags);
        Assert.Contains("Release", tags);

        var policy = await CreatePolicyAsync(adminClient, "Case Sensitive", keepLastCount: 1, protectedTagPatterns: "v*");
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
        Assert.Equal(3, report.EvaluatedTagsCount);
        Assert.Equal(["Release"], report.Items.Where(i => i.Action == "WouldDelete").Select(i => i.Tag));
    }

    [Fact]
    public async Task ExecutePolicy_RejectsALiveRunWhileAnotherIsInProgress_ButAllowsDryRuns()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        _factory.RegistryHandler.SetDemoTagManifest("build-old", "sha256:cc11111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(30));
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:cc22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(1));
        var policy = await CreatePolicyAsync(adminClient, "Gate", keepLastCount: 1, protectedTagPatterns: "v*");

        var gate = _factory.Services.GetRequiredService<RetentionRunGate>();
        using (var lease = gate.TryEnter())
        {
            Assert.NotNull(lease); // stands in for a run that is still deleting

            var blocked = await adminClient.PostAsync($"/api/v1/RetentionPolicy/{policy.Id}/run?dryRun=false", null, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
            var problem = await blocked.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ResponseMessages.RetentionRunInProgress, problem!.Detail);

            var preview = await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
            Assert.Equal(1, preview.DeletedTagsCount);

            Assert.Contains("build-old", await GetTagsAsync(adminClient));
        }

        var live = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(1, live.DeletedTagsCount);
        using var probe = gate.TryEnter();
        Assert.NotNull(probe); // released after the run
    }

    [Fact]
    public async Task RunNow_AnswersBeforeTheRunFinishes_AndReportsProgressAndTheResultAfterwards()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        _factory.RegistryHandler.SetDemoTagManifest("build-old", "sha256:ee11111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(30));
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:ee22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(1));
        var policy = await CreatePolicyAsync(adminClient, "Background", keepLastCount: 1, protectedTagPatterns: "v*");

        var missing = await adminClient.PostAsync("/api/v1/RetentionPolicy/999999/run?dryRun=false", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var unknownRun = await adminClient.GetAsync("/api/v1/RetentionPolicy/runs/does-not-exist", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknownRun.StatusCode);

        // A slow registry: the request must come back at once, with the run still going.
        _factory.RegistryHandler.ResponseDelay = TimeSpan.FromSeconds(1);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var started = await StartRunAsync(adminClient, policy.Id, dryRun: false);
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Run Now took {stopwatch.Elapsed} to answer.");
        Assert.Equal(("Running", "Background", false, "Admin"), (started.Status, started.PolicyName, started.DryRun, started.StartedBy));
        Assert.Null(started.Result);

        // While it runs, a second live run is refused and the run is listed.
        var second = await adminClient.PostAsync($"/api/v1/RetentionPolicy/{policy.Id}/run?dryRun=false", null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var runs = await adminClient.GetFromJsonAsync<List<RetentionRunDto>>("/api/v1/RetentionPolicy/runs", TestContext.Current.CancellationToken);
        Assert.Contains(runs!, r => r.RunId == started.RunId && r.Status == "Running");

        var finished = await WaitForRunAsync(adminClient, started.RunId);
        _factory.RegistryHandler.ResponseDelay = TimeSpan.Zero;
        Assert.Equal("Completed", finished.Status);
        Assert.NotNull(finished.FinishedAt);
        Assert.Equal((1, 1), (finished.RepositoriesProcessed, finished.RepositoriesTotal));
        Assert.Equal(1, finished.Result!.DeletedTagsCount);
        Assert.DoesNotContain("build-old", await GetTagsAsync(adminClient));

        // The run is still attributed to the admin who started it, not to "system".
        var auditLogs = await adminClient.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=50",
            TestContext.Current.CancellationToken);
        Assert.Contains(auditLogs!.Data, l => l.Description == nameof(AuditLogEnums.Description.Retention_Policy_Executed) && l.Username == "Admin");
        Assert.Contains(auditLogs.Data, l => l.Description == nameof(AuditLogEnums.Description.Manifest_Deleted) && l.Username == "Admin");
    }

    [Fact]
    public async Task RunNow_WhenTheRegistryIsUnreachable_EndsAsFailedWithTheReason()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var policy = await CreatePolicyAsync(adminClient, "Unreachable", keepLastCount: 1);

        _factory.RegistryHandler.FailRequests(path => path == "/v2/_catalog");
        var run = await WaitForRunAsync(adminClient, (await StartRunAsync(adminClient, policy.Id, dryRun: false)).RunId);
        _factory.RegistryHandler.ClearFaults();

        Assert.Equal(("Failed", ResponseMessages.RegistryUpstreamError), (run.Status, run.Error));
        Assert.Null(run.Result);
        using var probe = _factory.Services.GetRequiredService<RetentionRunGate>().TryEnter();
        Assert.NotNull(probe); // a failed run releases the gate too
    }

    [Fact]
    public async Task Scheduling_EnablingAPolicyStartsItsClock_AndAFailedRunBacksOff()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        _factory.RegistryHandler.SetDemoTagManifest("build-old", "sha256:dd11111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(30));
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:dd22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(1));

        var save = new SaveRetentionPolicyDto { Name = "Enable Later", RepositoryPattern = "team-a/*", KeepLastCount = 1, ProtectedTagPatterns = "v*", RunIntervalHours = 6, IsEnabled = false };
        var createRes = await adminClient.PostAsJsonAsync("/api/v1/RetentionPolicy", save, TestContext.Current.CancellationToken);
        createRes.EnsureSuccessStatusCode();
        var created = await createRes.Content.ReadFromJsonAsync<RetentionPolicyDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(created!.NextRunAt);

        // Backdate creation: enabling an old policy must still wait a full interval.
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        await db.RetentionPolicies.Where(p => p.Id == created.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.CreatedAt, DateTime.UtcNow.AddDays(-60)), TestContext.Current.CancellationToken);

        save.IsEnabled = true;
        (await adminClient.PutAsJsonAsync($"/api/v1/RetentionPolicy/{created.Id}", save, TestContext.Current.CancellationToken)).EnsureSuccessStatusCode();
        var enabled = await adminClient.GetFromJsonAsync<RetentionPolicyDto>($"/api/v1/RetentionPolicy/{created.Id}", TestContext.Current.CancellationToken);
        Assert.InRange(enabled!.NextRunAt!.Value, DateTime.UtcNow.AddHours(5), DateTime.UtcNow.AddHours(7));

        var repo = scope.ServiceProvider.GetRequiredService<MobyGuard.Repos.RetentionPolicyRepository>();
        Assert.Equal(0, await repo.ExecuteDueScheduledPoliciesAsync());

        // Due now, but the registry catalog is down: the run fails and is retried later, not every minute.
        await db.RetentionPolicies.Where(p => p.Id == created.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextRunAt, DateTime.UtcNow.AddMinutes(-1)), TestContext.Current.CancellationToken);
        _factory.RegistryHandler.FailRequests(path => path == "/v2/_catalog");
        Assert.Equal(0, await repo.ExecuteDueScheduledPoliciesAsync());
        _factory.RegistryHandler.ClearFaults();

        var backedOff = await adminClient.GetFromJsonAsync<RetentionPolicyDto>($"/api/v1/RetentionPolicy/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Null(backedOff!.LastRunAt);
        Assert.InRange(backedOff.NextRunAt!.Value, DateTime.UtcNow.AddMinutes(10), DateTime.UtcNow.AddMinutes(20));
        Assert.Equal(0, await repo.ExecuteDueScheduledPoliciesAsync());
    }

    [Fact]
    public async Task ScheduledRun_IsAttributedToSystem_AndDoesNotDependOnTheFirstUserAccount()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        const string oldDigest = "sha256:ee11111111111111111111111111111111111111111111111111111111111111";
        _factory.RegistryHandler.SetDemoTagManifest("build-old", oldDigest, DaysAgoIso(30));
        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:ee22222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(1));
        var policy = await CreatePolicyAsync(adminClient, "Nightly", keepLastCount: 1, protectedTagPatterns: "v*", runIntervalHours: 24);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        await db.RetentionPolicies.Where(p => p.Id == policy.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextRunAt, DateTime.UtcNow.AddMinutes(-1)), TestContext.Current.CancellationToken);

        // The scheduler used to borrow the lowest-id account; demoting it must not change what retention sees.
        var firstUserId = await db.Users.MinAsync(u => u.Id, TestContext.Current.CancellationToken);
        await db.Users.Where(u => u.Id == firstUserId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.UserTypeId, (int)PrimaryKeys.UserTypes.User), TestContext.Current.CancellationToken);

        var repo = scope.ServiceProvider.GetRequiredService<MobyGuard.Repos.RetentionPolicyRepository>();
        Assert.Equal(1, await repo.ExecuteDueScheduledPoliciesAsync());
        Assert.Contains($"DELETE /v2/team-a/demo-app/manifests/{oldDigest}", _factory.RegistryHandler.RequestLog);

        var rows = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Description == nameof(AuditLogEnums.Description.Retention_Policy_Executed)
                        || a.Description == nameof(AuditLogEnums.Description.Manifest_Deleted))
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(AuditService.SystemActor, r.Username);
            Assert.Null(r.ActorUserId);
        });
    }

    [Fact]
    public async Task ARetentionRun_SendsOneSummary_InsteadOfAMessagePerDeletedImage_AndARunThatChangedNothingSendsNone()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        var channelRes = await adminClient.PostAsJsonAsync(
            "/api/v1/WebhookSubscription",
            new MobyGuard.Database.Dtos.WebhookSubscriptionDtos.SaveWebhookSubscriptionDto
            {
                Name = "everything",
                Provider = "Slack",
                TargetUrl = "https://hooks.slack.com/services/T1/B1/everything",
                RepositoryPattern = "*",
                NotifyOnPush = true,
                NotifyOnDelete = true,
                NotifyOnRetention = true,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, channelRes.StatusCode);

        _factory.RegistryHandler.SetDemoTagManifest("build-new", "sha256:f111111111111111111111111111111111111111111111111111111111111111", DaysAgoIso(1));
        _factory.RegistryHandler.SetDemoTagManifest("build-old", "sha256:f222222222222222222222222222222222222222222222222222222222222222", DaysAgoIso(10));
        _factory.RegistryHandler.SetDemoTagManifest("build-older", "sha256:f333333333333333333333333333333333333333333333333333333333333333", DaysAgoIso(20));
        var policy = await CreatePolicyAsync(adminClient, "Newest Build", keepLastCount: 1, protectedTagPatterns: "v*");

        // Two images deleted: one message for the run, none per image.
        _factory.OutboundWebhookHandler.Reset();
        var report = await RunPolicyAsync(adminClient, policy.Id, dryRun: false);
        Assert.Equal(2, report.DeletedDigestsCount);
        await _factory.WaitForOutboundWebhooksAsync();
        var summary = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests);
        Assert.Contains("Retention Policy Executed", summary.Body);
        Assert.Contains("deleted 2 tags (2 images) in 1 repository: team-a/demo-app (2)", summary.Body);

        // The scope field names the policy's patterns only; the summary is in the message text.
        var texts = new List<string>();
        void Collect(System.Text.Json.JsonElement e)
        {
            switch (e.ValueKind)
            {
                case System.Text.Json.JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Collect(p.Value); break;
                case System.Text.Json.JsonValueKind.Array: foreach (var i in e.EnumerateArray()) Collect(i); break;
                case System.Text.Json.JsonValueKind.String: texts.Add(e.GetString()!); break;
            }
        }
        Collect(System.Text.Json.JsonDocument.Parse(summary.Body).RootElement);
        Assert.Contains("*Repository / Scope:*\n`team-a/*`", texts);

        // The same policy again finds nothing to delete, which is not worth a message.
        _factory.OutboundWebhookHandler.Reset();
        Assert.Equal(0, (await RunPolicyAsync(adminClient, policy.Id, dryRun: false)).DeletedTagsCount);
        await _factory.WaitForOutboundWebhooksAsync();
        Assert.Empty(_factory.OutboundWebhookHandler.ReceivedRequests);

        // A deletion the registry refuses is worth one, although nothing was deleted.
        const string refusedDigest = "sha256:f444444444444444444444444444444444444444444444444444444444444444";
        _factory.RegistryHandler.SetDemoTagManifest("build-refused", refusedDigest, DaysAgoIso(30));
        _factory.RegistryHandler.FailRequests(path => path.EndsWith($"/manifests/{refusedDigest}"), HttpMethod.Delete);
        Assert.Equal(1, (await RunPolicyAsync(adminClient, policy.Id, dryRun: false)).FailedDeletionsCount);
        _factory.RegistryHandler.ClearFaults();
        await _factory.WaitForOutboundWebhooksAsync();
        var failure = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests);
        Assert.Contains("1 deletion failed", failure.Body);
        Assert.DoesNotContain("deleted 0", failure.Body);

        // A dry run sends nothing, and an image deleted by hand is still notified on its own.
        _factory.OutboundWebhookHandler.Reset();
        await RunPolicyAsync(adminClient, policy.Id, dryRun: true);
        var manualDelete = await adminClient.DeleteAsync(
            "/api/v1/Registry/manifest?repositoryName=team-a/demo-app&reference=build-refused",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, manualDelete.StatusCode);
        await _factory.WaitForOutboundWebhooksAsync();
        var deleted = Assert.Single(_factory.OutboundWebhookHandler.ReceivedRequests);
        Assert.Contains("Image Deleted", deleted.Body);
    }

    [Fact]
    public void RetentionNotification_NamesTheRepositoriesWithTheMostDeletions_AndCountsTheRest()
    {
        var result = new RetentionExecutionResultDto
        {
            PolicyName = "Nightly",
            DeletedDigestsCount = 13,
            DeletedTagsCount = 14,
            SkippedRepositoriesCount = 1
        };
        for (var i = 1; i <= RetentionPolicyRepositoryLimit + 2; i++)
        {
            result.Items.Add(new RetentionTagActionDto { Repository = $"team/app-{i:D2}", Tag = "a", Action = "Deleted" });
        }

        result.Items.Add(new RetentionTagActionDto { Repository = "team/app-07", Tag = "b", Action = "Deleted" });
        result.Items.Add(new RetentionTagActionDto { Repository = "team/app-07", Tag = "c", Action = "Kept" });
        result.Items.Add(new RetentionTagActionDto { Repository = "team/broken", Action = "Error" });

        var text = MobyGuard.Repos.RetentionPolicyRepository.DescribeRunForNotification(result);

        Assert.Equal(
            "policy 'Nightly': deleted 14 tags (13 images) in 12 repositories: team/app-07 (2), team/app-01 (1), " +
            "team/app-02 (1), team/app-03 (1), team/app-04 (1), team/app-05 (1), team/app-06 (1), team/app-08 (1), " +
            "team/app-09 (1), team/app-10 (1) and 2 more; 1 repository skipped because the registry could not be read",
            text);

        Assert.Null(MobyGuard.Repos.RetentionPolicyRepository.DescribeRunForNotification(
            new RetentionExecutionResultDto { PolicyName = "Nightly" }));
    }

    private const int RetentionPolicyRepositoryLimit = MobyGuard.Repos.RetentionPolicyRepository.NotifiedRepositoriesLimit;

    private static string DaysAgoIso(int days) => DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-ddTHH:mm:ssZ");

    private static async Task<RetentionPolicyDto> CreatePolicyAsync(
        HttpClient client,
        string name,
        int? keepLastCount = null,
        int? maxAgeDays = null,
        string protectedTagPatterns = "",
        string repositoryPattern = "team-a/*",
        int? runIntervalHours = null,
        string countedTagPatterns = "",
        string uncountedTagPatterns = "")
    {
        var res = await client.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = name,
                RepositoryPattern = repositoryPattern,
                KeepLastCount = keepLastCount,
                CountedTagPatterns = countedTagPatterns,
                UncountedTagPatterns = uncountedTagPatterns,
                MaxAgeDays = maxAgeDays,
                ProtectedTagPatterns = protectedTagPatterns,
                RunIntervalHours = runIntervalHours,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        res.EnsureSuccessStatusCode();
        var policy = await res.Content.ReadFromJsonAsync<RetentionPolicyDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(policy);
        return policy;
    }

    private static async Task<RetentionExecutionResultDto> RunPolicyAsync(HttpClient client, int policyId, bool dryRun)
    {
        var run = await StartRunAsync(client, policyId, dryRun);
        run = await WaitForRunAsync(client, run.RunId);
        Assert.True(run.Status == "Completed", $"Run ended as {run.Status}: {run.Error}");
        Assert.NotNull(run.Result);
        return run.Result;
    }

    private static async Task<RetentionRunDto> StartRunAsync(HttpClient client, int policyId, bool dryRun)
    {
        var res = await client.PostAsync(
            $"/api/v1/RetentionPolicy/{policyId}/run?dryRun={(dryRun ? "true" : "false")}",
            null,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        var run = await res.Content.ReadFromJsonAsync<RetentionRunDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(run);
        Assert.EndsWith($"/runs/{run.RunId}", res.Headers.Location?.ToString());
        return run;
    }

    private static async Task<RetentionRunDto> WaitForRunAsync(HttpClient client, string runId)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var run = await client.GetFromJsonAsync<RetentionRunDto>(
                $"/api/v1/RetentionPolicy/runs/{runId}",
                TestContext.Current.CancellationToken);
            Assert.NotNull(run);
            if (run.Status != "Running")
            {
                return run;
            }

            Assert.True(DateTime.UtcNow < deadline, "Retention run did not finish within 30 seconds.");
            await Task.Delay(20, TestContext.Current.CancellationToken);
        }
    }

    private static async Task<List<string>> GetTagsAsync(HttpClient client, string repository = "team-a/demo-app")
    {
        var tags = await client.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            $"/api/v1/Registry/tags?repositoryName={repository}&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tags);
        return tags.Tags;
    }

    [Fact]
    public async Task ScheduledExecution_AutomaticallyRunsDuePolicies_AndSkipsRecentlyRunPolicies()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        const string digestKeep = "sha256:c222222222222222222222222222222222222222222222222222222222222222";
        const string digestDrop = "sha256:c111111111111111111111111111111111111111111111111111111111111111";

        _factory.RegistryHandler.SetDemoTagManifest("scheduled-keep", digestKeep, "2026-11-14T15:00:00Z");
        _factory.RegistryHandler.SetDemoTagManifest("scheduled-drop", digestDrop, "2026-11-10T10:00:00Z");

        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RetentionPolicy",
            new SaveRetentionPolicyDto
            {
                Name = "Daily Scheduled Cleanup",
                RepositoryPattern = "team-a/*",
                KeepLastCount = 1,
                ProtectedTagPatterns = "v*",
                RunIntervalHours = 24,
                IsEnabled = true
            },
            TestContext.Current.CancellationToken);
        createRes.EnsureSuccessStatusCode();
        var created = await createRes.Content.ReadFromJsonAsync<RetentionPolicyDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Equal(24, created.RunIntervalHours);
        Assert.NotNull(created.NextRunAt);

        // The first automatic run is one interval after creation, as the UI shows: never right away.
        Assert.InRange(created.NextRunAt!.Value, DateTime.UtcNow.AddHours(23), DateTime.UtcNow.AddHours(25));

        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<MobyGuard.Repos.RetentionPolicyRepository>();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();

            Assert.Equal(0, await repo.ExecuteDueScheduledPoliciesAsync());
            Assert.Contains("scheduled-drop", await GetTagsAsync(adminClient));

            // Once NextRunAt has passed, the next tick runs the policy and schedules the following run.
            await db.RetentionPolicies
                .Where(p => p.Id == created.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.NextRunAt, DateTime.UtcNow.AddMinutes(-1)), TestContext.Current.CancellationToken);

            Assert.Equal(1, await repo.ExecuteDueScheduledPoliciesAsync());
            Assert.Equal(0, await repo.ExecuteDueScheduledPoliciesAsync());
        }

        var afterRun = await adminClient.GetFromJsonAsync<RetentionPolicyDto>($"/api/v1/RetentionPolicy/{created.Id}", TestContext.Current.CancellationToken);
        Assert.NotNull(afterRun?.LastRunAt);
        Assert.InRange(afterRun.NextRunAt!.Value, afterRun.LastRunAt.Value.AddHours(24).AddSeconds(-1), afterRun.LastRunAt.Value.AddHours(24).AddSeconds(1));

        var tagsAfterScheduledRun = await adminClient.GetFromJsonAsync<RegistryRepositoryTagsDto>(
            "/api/v1/Registry/tags?repositoryName=team-a/demo-app&refresh=true",
            TestContext.Current.CancellationToken);
        Assert.NotNull(tagsAfterScheduledRun);
        Assert.Contains("scheduled-keep", tagsAfterScheduledRun.Tags);
        Assert.DoesNotContain("scheduled-drop", tagsAfterScheduledRun.Tags);
    }

    [Fact]
    public async Task SchedulerMaintenanceTick_PurgesExpiredAuditLogsOnSchedule_WithoutDeletingRecentRows()
    {
        var nowUtc = DateTime.UtcNow;
        var retentionDays = _factory.Services.GetRequiredService<IOptions<AuditLogOptions>>().Value.RetentionDays;
        Assert.Equal(365, retentionDays);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            db.AuditLogs.AddRange(
                new AuditLog("old-user", "repo/old", "pull", nameof(AuditLogEnums.Description.Token_Issued))
                {
                    CreatedAt = nowUtc.AddDays(-(retentionDays + 5)),
                    UpdatedAt = nowUtc.AddDays(-(retentionDays + 5))
                },
                new AuditLog("recent-user", "repo/recent", "pull", nameof(AuditLogEnums.Description.Token_Issued))
                {
                    CreatedAt = nowUtc.AddDays(-1),
                    UpdatedAt = nowUtc.AddDays(-1)
                },
                new AuditLog("last-quarter-user", "repo/recent", "pull", nameof(AuditLogEnums.Description.Token_Issued))
                {
                    CreatedAt = nowUtc.AddDays(-100),
                    UpdatedAt = nowUtc.AddDays(-100)
                });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var scheduler = _factory.Services.GetRequiredService<RetentionPolicySchedulerService>();

        var (_, firstPurged) = await scheduler.RunMaintenanceTickAsync(nowUtc, TestContext.Current.CancellationToken);
        Assert.Equal(1, firstPurged);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            Assert.False(await db.AuditLogs.AnyAsync(a => a.Username == "old-user", TestContext.Current.CancellationToken));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Username == "recent-user", TestContext.Current.CancellationToken));
            Assert.True(await db.AuditLogs.AnyAsync(a => a.Username == "last-quarter-user", TestContext.Current.CancellationToken));

            // Add another expired row and confirm hourly throttling skips cleanup 5 minutes later, then purges 2 hours later
            db.AuditLogs.Add(new AuditLog("expired-later", "repo/later", "pull", nameof(AuditLogEnums.Description.Token_Issued))
            {
                CreatedAt = nowUtc.AddDays(-(retentionDays + 1)),
                UpdatedAt = nowUtc.AddDays(-(retentionDays + 1))
            });
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var (_, skippedPurge) = await scheduler.RunMaintenanceTickAsync(nowUtc.AddMinutes(5), TestContext.Current.CancellationToken);
        Assert.Equal(0, skippedPurge);

        var (_, secondPurged) = await scheduler.RunMaintenanceTickAsync(nowUtc.AddHours(2), TestContext.Current.CancellationToken);
        Assert.Equal(1, secondPurged);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            Assert.False(await db.AuditLogs.AnyAsync(a => a.Username == "expired-later", TestContext.Current.CancellationToken));
        }
    }
}

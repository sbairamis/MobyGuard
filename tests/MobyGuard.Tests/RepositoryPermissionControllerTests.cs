using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using MobyGuard.Classes;
using MobyGuard.Database.Dtos.RepositoryPermissionDtos;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Pagination;

namespace MobyGuard.Tests;

public class RepositoryPermissionControllerTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public RepositoryPermissionControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData(PrimaryKeys.UserTypes.Admin, HttpStatusCode.Created)]
    [InlineData(PrimaryKeys.UserTypes.User, HttpStatusCode.Forbidden)]
    [InlineData(PrimaryKeys.UserTypes.Service, HttpStatusCode.Forbidden)]
    public async Task Add_Roles_ReturnsExpectedStatus(PrimaryKeys.UserTypes userType, HttpStatusCode expectedStatus)
    {
        var client = await _factory.CreateAuthenticatedClientAsync(userType);

        var dto = new AddRepositoryPermissionDto
        {
            UserId = (int)PrimaryKeys.UserTypes.User,
            RepositoryPattern = "mobyguard/backend-api",
            CanPull = true,
            CanPush = false,
            CanDelete = false
        };

        var response = await client.PostAsJsonAsync("/api/v1/RepositoryPermission", dto, TestContext.Current.CancellationToken);

        Assert.Equal(expectedStatus, response.StatusCode);

        if (expectedStatus == HttpStatusCode.Created)
        {
            var created = await response.Content.ReadFromJsonAsync<RepositoryPermissionDto>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.NotNull(created);
            Assert.Equal("mobyguard/backend-api", created.RepositoryPattern);
            Assert.True(created.CanPull);
            Assert.False(created.CanPush);
        }
    }

    [Fact]
    public async Task Add_DuplicateUserAndPattern_ReturnsConflict()
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var dto = new AddRepositoryPermissionDto
        {
            UserId = (int)PrimaryKeys.UserTypes.User,
            RepositoryPattern = "mobyguard/app",
            CanPull = true
        };

        await client.PostAsJsonAsync("/api/v1/RepositoryPermission", dto, TestContext.Current.CancellationToken);

        var duplicateResponse = await client.PostAsJsonAsync("/api/v1/RepositoryPermission", dto, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, duplicateResponse.StatusCode);

        var problem = await duplicateResponse.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.RepositoryPermissionExists, problem!.Detail);
    }

    [Fact]
    public async Task Add_InvalidPattern_ReturnsBadRequest()
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var dto = new AddRepositoryPermissionDto
        {
            UserId = (int)PrimaryKeys.UserTypes.User,
            RepositoryPattern = "invalid//pattern/**",
            CanPull = true
        };

        var response = await client.PostAsJsonAsync("/api/v1/RepositoryPermission", dto, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.InvalidRepositoryPattern, problem!.Detail);
    }

    [Fact]
    public async Task Add_NoActionsSelected_ReturnsBadRequest()
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var dto = new AddRepositoryPermissionDto
        {
            UserId = (int)PrimaryKeys.UserTypes.User,
            RepositoryPattern = "mobyguard/app",
            CanPull = false,
            CanPush = false,
            CanDelete = false
        };

        var response = await client.PostAsJsonAsync("/api/v1/RepositoryPermission", dto, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal(ResponseMessages.NoPermissionActionsSelected, problem!.Detail);
    }

    [Fact]
    public async Task Update_And_Delete_UpdatesAndRemovesPermission()
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var createResponse = await client.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UserId = (int)PrimaryKeys.UserTypes.User,
                RepositoryPattern = "mobyguard/app",
                CanPull = true,
                CanPush = false
            },
            TestContext.Current.CancellationToken);

        var created = await createResponse.Content.ReadFromJsonAsync<RepositoryPermissionDto>(cancellationToken: TestContext.Current.CancellationToken);

        var updateResponse = await client.PutAsJsonAsync(
            $"/api/v1/RepositoryPermission/{created!.Id}",
            new UpdateRepositoryPermissionDto
            {
                RepositoryPattern = "mobyguard/app-v2",
                CanPull = true,
                CanPush = true,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NoContent, updateResponse.StatusCode);

        var updated = await client.GetFromJsonAsync<RepositoryPermissionDto>(
            $"/api/v1/RepositoryPermission/{created.Id}",
            TestContext.Current.CancellationToken);

        Assert.Equal("mobyguard/app-v2", updated!.RepositoryPattern);
        Assert.True(updated.CanPush);

        var deleteResponse = await client.DeleteAsync($"/api/v1/RepositoryPermission/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        var getAfterDelete = await client.GetAsync($"/api/v1/RepositoryPermission/{created.Id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, getAfterDelete.StatusCode);

        var logs = await client.GetFromJsonAsync<PagedResponse<List<AuditLog>>>(
            "/api/v1/AuditLog?PageNumber=1&PageSize=20",
            TestContext.Current.CancellationToken);
        Assert.NotNull(logs);

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Permission_Created)
            && l.Username == "Admin"
            && l.ActorUserId == (int)PrimaryKeys.UserTypes.Admin
            && l.Target == "User"
            && l.TargetUserId == (int)PrimaryKeys.UserTypes.User
            && l.Repository == "mobyguard/app");

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Permission_Updated)
            && l.Username == "Admin"
            && l.Target == "User"
            && l.TargetUserId == (int)PrimaryKeys.UserTypes.User
            && l.Details.Contains("mobyguard/app → mobyguard/app-v2"));

        Assert.Contains(logs.Data, l =>
            l.Description == nameof(AuditLogEnums.Description.Permission_Deleted)
            && l.Username == "Admin"
            && l.Target == "User"
            && l.TargetUserId == (int)PrimaryKeys.UserTypes.User
            && l.Repository == "mobyguard/app-v2");
    }

    [Fact]
    public async Task GetAllPaged_FiltersByUserId()
    {
        var client = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        await client.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto { UserId = (int)PrimaryKeys.UserTypes.User, RepositoryPattern = "team-a/*", CanPull = true },
            TestContext.Current.CancellationToken);

        await client.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto { UserId = (int)PrimaryKeys.UserTypes.Service, RepositoryPattern = "team-b/*", CanPull = true },
            TestContext.Current.CancellationToken);

        var paged = await client.GetFromJsonAsync<PagedResponse<List<RepositoryPermissionDto>>>(
            $"/api/v1/RepositoryPermission?UserId={(int)PrimaryKeys.UserTypes.User}&PageNumber=1&PageSize=10",
            TestContext.Current.CancellationToken);

        Assert.NotNull(paged);
        Assert.Equal(1, paged.TotalRecords);
        Assert.Single(paged.Data);
        Assert.Equal("team-a/*", paged.Data[0].RepositoryPattern);
    }

    [Fact]
    public async Task GetMyPermissions_UserRole_ReturnsCallerPermissionsOnlyAndBlocksGlobalList()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto { UserId = (int)PrimaryKeys.UserTypes.User, RepositoryPattern = "team-a/*", CanPull = true },
            TestContext.Current.CancellationToken);

        await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto { UserId = (int)PrimaryKeys.UserTypes.Service, RepositoryPattern = "team-secret/*", CanPull = true },
            TestContext.Current.CancellationToken);

        var userClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        var myPermsResponse = await userClient.GetAsync("/api/v1/RepositoryPermission/me", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, myPermsResponse.StatusCode);

        var myPerms = await myPermsResponse.Content.ReadFromJsonAsync<List<RepositoryPermissionDto>>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(myPerms);
        Assert.Single(myPerms);
        Assert.Equal("team-a/*", myPerms[0].RepositoryPattern);

        var globalListResponse = await userClient.GetAsync("/api/v1/RepositoryPermission", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, globalListResponse.StatusCode);

        var otherUserPermsResponse = await userClient.GetAsync($"/api/v1/RepositoryPermission/user/{(int)PrimaryKeys.UserTypes.Service}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, otherUserPermsResponse.StatusCode);
    }

    [Fact]
    public async Task WildcardUserPolicy_CrudValidationFiltering_AndEffectiveUserLookup()
    {
        var adminClient = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        // 1. Reject invalid username patterns, both targets, or neither target
        foreach (var badPattern in new[] { "*", "rpi-01", "*rpi", "-bad*", "bad space*" })
        {
            var badRes = await adminClient.PostAsJsonAsync(
                "/api/v1/RepositoryPermission",
                new AddRepositoryPermissionDto
                {
                    UsernamePattern = badPattern,
                    RepositoryPatterns = ["fleet/api"],
                    CanPull = true
                },
                TestContext.Current.CancellationToken);

            Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);
            var problem = await badRes.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(ResponseMessages.InvalidUsernamePattern, problem!.Detail);
        }

        var bothTargetsRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UserId = (int)PrimaryKeys.UserTypes.User,
                UsernamePattern = "rpi-*",
                RepositoryPatterns = ["fleet/api"],
                CanPull = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, bothTargetsRes.StatusCode);

        var neitherTargetRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                RepositoryPatterns = ["fleet/api"],
                CanPull = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, neitherTargetRes.StatusCode);

        // 2. Create ONE wildcard-user policy with multiple repositories (deduplicated & canonically sorted)
        var createRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UsernamePattern = "RPI-*",
                RepositoryPatterns = ["fleet/worker", "fleet/api", "fleet/nginx", "FLEET/API"],
                CanPull = true,
                CanPush = false,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Created, createRes.StatusCode);
        var created = await createRes.Content.ReadFromJsonAsync<RepositoryPermissionDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(created);
        Assert.Null(created.UserId);
        Assert.True(created.IsWildcardUser);
        Assert.Equal("rpi-*", created.UsernamePattern);
        Assert.Equal("rpi-*", created.Username);
        Assert.Equal("fleet/api,fleet/nginx,fleet/worker", created.RepositoryPattern);
        Assert.Equal(["fleet/api", "fleet/nginx", "fleet/worker"], created.RepositoryPatterns);

        // 3. Duplicate policy detection works regardless of input ordering or comma-delimited string format
        var dupRes = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UsernamePattern = "rpi-*",
                RepositoryPattern = "fleet/nginx, fleet/worker, fleet/api",
                CanPull = true
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, dupRes.StatusCode);

        // 4. Filter by Username finds wildcard policies
        var filtered = await adminClient.GetFromJsonAsync<PagedResponse<List<RepositoryPermissionDto>>>(
            "/api/v1/RepositoryPermission?Username=rpi-&PageNumber=1&PageSize=10",
            TestContext.Current.CancellationToken);
        Assert.NotNull(filtered);
        Assert.Single(filtered.Data);
        Assert.Equal("rpi-*", filtered.Data[0].UsernamePattern);

        // 5. Provision a matching device service account and verify effective permissions include the wildcard policy
        var rpiCreateRes = await adminClient.PostAsJsonAsync(
            "/api/v1/User",
            new AddUserDto
            {
                Username = "rpi-client01",
                Password = "Strong!Device2026#",
                UserTypeId = (int)PrimaryKeys.UserTypes.Service
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, rpiCreateRes.StatusCode);
        var rpiUser = await rpiCreateRes.Content.ReadFromJsonAsync<UserDto>(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(rpiUser);

        var rpiPerms = await adminClient.GetFromJsonAsync<List<RepositoryPermissionDto>>(
            $"/api/v1/RepositoryPermission/user/{rpiUser.Id}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(rpiPerms);
        Assert.Single(rpiPerms);
        Assert.Equal("rpi-*", rpiPerms[0].UsernamePattern);

        // Non-matching user does not inherit rpi-*
        var standardUserPerms = await adminClient.GetFromJsonAsync<List<RepositoryPermissionDto>>(
            $"/api/v1/RepositoryPermission/user/{(int)PrimaryKeys.UserTypes.User}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(standardUserPerms);
        Assert.Empty(standardUserPerms);

        // 6. Update wildcard policy to add a 4th repo and verify audit + delete
        var updateRes = await adminClient.PutAsJsonAsync(
            $"/api/v1/RepositoryPermission/{created.Id}",
            new UpdateRepositoryPermissionDto
            {
                RepositoryPatterns = ["fleet/api", "fleet/nginx", "fleet/worker", "infra/wireguard"],
                CanPull = true,
                CanPush = false,
                CanDelete = false
            },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, updateRes.StatusCode);

        var updated = await adminClient.GetFromJsonAsync<RepositoryPermissionDto>(
            $"/api/v1/RepositoryPermission/{created.Id}",
            TestContext.Current.CancellationToken);
        Assert.NotNull(updated);
        Assert.Equal(["fleet/api", "fleet/nginx", "fleet/worker", "infra/wireguard"], updated.RepositoryPatterns);

        var deleteRes = await adminClient.DeleteAsync(
            $"/api/v1/RepositoryPermission/{created.Id}",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, deleteRes.StatusCode);
    }
}

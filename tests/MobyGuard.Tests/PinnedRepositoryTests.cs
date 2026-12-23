using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.RegistryDtos;
using MobyGuard.Database.Dtos.RepositoryPermissionDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Repos;

namespace MobyGuard.Tests;

public class PinnedRepositoryTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string PinsUrl = "/api/v1/Registry/repositories/pins";
    private readonly CustomWebApplicationFactory _factory;

    public PinnedRepositoryTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> Pin(HttpClient client, string repository) =>
        client.PutAsync($"{PinsUrl}?repositoryName={Uri.EscapeDataString(repository)}", null, Token);

    private static Task<HttpResponseMessage> Unpin(HttpClient client, string repository) =>
        client.DeleteAsync($"{PinsUrl}?repositoryName={Uri.EscapeDataString(repository)}", Token);

    private static async Task<Dictionary<string, bool>> PinnedFlags(HttpClient client)
    {
        var repositories = await client.GetFromJsonAsync<List<RegistryRepositoryDto>>("/api/v1/Registry/repositories", Token);
        Assert.NotNull(repositories);
        return repositories.ToDictionary(r => r.Name, r => r.IsPinned);
    }

    private async Task GrantUserPullOnTeamAAsync(HttpClient adminClient)
    {
        var response = await adminClient.PostAsJsonAsync(
            "/api/v1/RepositoryPermission",
            new AddRepositoryPermissionDto
            {
                UserId = (int)PrimaryKeys.UserTypes.User,
                RepositoryPattern = "team-a/*",
                CanPull = true
            },
            Token);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Pins_ShowOnlyInTheListOfTheAccountThatMadeThem()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnTeamAAsync(admin);
        var user = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        Assert.Equal(HttpStatusCode.NoContent, (await Pin(user, "team-a/demo-app")).StatusCode);

        Assert.True((await PinnedFlags(user))["team-a/demo-app"]);
        Assert.All(await PinnedFlags(admin), r => Assert.False(r.Value));
    }

    [Fact]
    public async Task PinAndUnpin_AreSafeToRepeat()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        Assert.Equal(HttpStatusCode.NoContent, (await Pin(admin, "team-b/secret-app")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Pin(admin, "/team-b/secret-app/ ")).StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            Assert.Equal(1, await context.PinnedRepositories.CountAsync(Token));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await Unpin(admin, "team-b/secret-app")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Unpin(admin, "team-b/secret-app")).StatusCode);
        Assert.False((await PinnedFlags(admin))["team-b/secret-app"]);
    }

    [Fact]
    public async Task Pin_IsRefused_ForARepositoryTheAccountMayNotPull_OrANameThatIsNotARepository()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnTeamAAsync(admin);
        var user = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);

        var forbidden = await Pin(user, "team-b/secret-app");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        var problem = await forbidden.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal(ResponseMessages.RegistryRepositoryAccessDenied, problem?.Detail);

        Assert.Equal(HttpStatusCode.BadRequest, (await Pin(user, "Team-A/Not Valid")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Unpin(user, "team-a/*")).StatusCode);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        Assert.Equal(0, await context.PinnedRepositories.CountAsync(Token));
    }

    [Fact]
    public async Task Pin_IsRefused_WhenTheAccountHasReachedTheLimit()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            context.PinnedRepositories.AddRange(Enumerable.Range(0, RegistryRepository.MaxPinnedRepositories)
                .Select(i => new PinnedRepository { UserId = (int)PrimaryKeys.UserTypes.Admin, Repository = $"old/repo-{i}" }));
            await context.SaveChangesAsync(Token);
        }

        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);

        var refused = await Pin(admin, "team-a/demo-app");
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        var problem = await refused.Content.ReadFromJsonAsync<ProblemDetails>(Token);
        Assert.Equal(ResponseMessages.TooManyPinnedRepositories, problem?.Detail);

        Assert.Equal(HttpStatusCode.NoContent, (await Unpin(admin, "old/repo-0")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Pin(admin, "team-a/demo-app")).StatusCode);
    }

    [Fact]
    public async Task Pins_AreDeletedWithTheAccount()
    {
        var admin = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.Admin);
        await GrantUserPullOnTeamAAsync(admin);
        var user = await _factory.CreateAuthenticatedClientAsync(PrimaryKeys.UserTypes.User);
        Assert.Equal(HttpStatusCode.NoContent, (await Pin(user, "team-a/demo-app")).StatusCode);

        var deleted = await admin.DeleteAsync($"/api/v1/User/{(int)PrimaryKeys.UserTypes.User}", Token);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        Assert.False(await context.PinnedRepositories.AnyAsync(Token));
    }
}

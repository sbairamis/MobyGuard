using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MobyGuard.Commands;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;
using MobyGuard.Services;

namespace MobyGuard.Tests;

public class ResetAdminPasswordCommandTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;

    public ResetAdminPasswordCommandTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task TheFirstAdministrator_GetsANewPassword_AndNobodyElse()
    {
        var (exitCode, output) = Run();
        var password = ReadPassword(output);

        Assert.Equal(0, exitCode);
        Assert.Contains("Username: Admin", output);
        Assert.Equal(24, password.Length);
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync("Admin", "admin"));
        Assert.Equal(HttpStatusCode.OK, await LoginAsync("Admin", password));
        Assert.Equal(HttpStatusCode.OK, await LoginAsync("User", "user"));

        Assert.NotEqual(password, ReadPassword(Run().Output));
    }

    [Fact]
    public async Task TheAuditLog_RecordsTheReset_WithoutThePassword()
    {
        var password = ReadPassword(Run().Output);

        using var scope = _factory.Services.CreateScope();
        var entry = await scope.ServiceProvider.GetRequiredService<DatabaseContext>().AuditLogs
            .SingleAsync(a => a.Description == nameof(AuditLogEnums.Description.Password_Reset), TestContext.Current.CancellationToken);

        Assert.Equal(AuditService.SystemActor, entry.Username);
        Assert.Equal("Admin", entry.Target);
        Assert.Contains(ResetAdminPasswordCommand.Name, entry.Details);
        Assert.DoesNotContain(password, entry.Details);
    }

    [Fact]
    public async Task ADisabledAdministrator_IsEnabled_WhenThereIsNoOther()
    {
        await ChangeUsersAsync(users => users
            .Where(u => u.UserTypeId == (int)PrimaryKeys.UserTypes.Admin)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false), TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.OK, await LoginAsync("Admin", ReadPassword(Run().Output)));
    }

    [Fact]
    public async Task WithoutAnAdministrator_ItFails_AndChangesNothing()
    {
        await ChangeUsersAsync(users => users
            .Where(u => u.UserTypeId == (int)PrimaryKeys.UserTypes.Admin)
            .ExecuteDeleteAsync(TestContext.Current.CancellationToken));

        var (exitCode, output) = Run();

        Assert.Equal(1, exitCode);
        Assert.DoesNotContain("New password", output);
        Assert.Equal(HttpStatusCode.OK, await LoginAsync("User", "user"));
    }

    private (int ExitCode, string Output) Run()
    {
        using var scope = _factory.Services.CreateScope();
        using var output = new StringWriter();
        return (scope.ServiceProvider.GetRequiredService<ResetAdminPasswordCommand>().Run(output), output.ToString());
    }

    private static string ReadPassword(string output)
        => output.Split('\n').Single(l => l.StartsWith("New password: ", StringComparison.Ordinal))["New password: ".Length..].Trim();

    private async Task ChangeUsersAsync(Func<DbSet<MobyGuard.Database.Models.User>, Task> change)
    {
        using var scope = _factory.Services.CreateScope();
        await change(scope.ServiceProvider.GetRequiredService<DatabaseContext>().Users);
    }

    private async Task<HttpStatusCode> LoginAsync(string username, string password)
        => (await _factory.CreateClient().PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = username, Password = password },
            TestContext.Current.CancellationToken)).StatusCode;
}

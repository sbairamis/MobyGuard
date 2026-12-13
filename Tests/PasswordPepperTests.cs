using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;

namespace Tests;

public class PasswordPepperTests : IClassFixture<CustomWebApplicationFactory>, IAsyncLifetime
{
    private const string Pepper = "test-pepper-0123456789abcdef0123456789abcdef";
    private const string OtherPepper = "other-pepper-0123456789abcdef0123456789abcde";

    private readonly CustomWebApplicationFactory _factory;

    public PasswordPepperTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync() => await _factory.ResetDatabaseAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void APepperedHash_NeedsTheSamePepper_AndCanBeMadeFromAnExistingHash()
    {
        var salt = PasswordHasher.GenerateSalt();
        var plain = Hasher(null);
        var peppered = Hasher(Pepper);
        var existingHash = plain.Hash("a-password", salt);

        var upgraded = peppered.AddPepper(existingHash);

        Assert.Equal(peppered.Hash("a-password", salt), upgraded);
        Assert.DoesNotContain(existingHash, upgraded);
        Assert.True(peppered.Verify("a-password", salt, upgraded));
        Assert.False(peppered.Verify("wrong", salt, upgraded));
        Assert.False(plain.Verify("a-password", salt, upgraded));
        Assert.False(Hasher(OtherPepper).Verify("a-password", salt, upgraded));

        Assert.True(peppered.UsesCurrentPepper(upgraded));
        Assert.False(Hasher(OtherPepper).UsesCurrentPepper(upgraded));
        Assert.False(PasswordHasher.IsPeppered(existingHash));
    }

    [Fact]
    public async Task SettingAPepper_ProtectsExistingAccounts_AndNewPasswords()
    {
        var ct = TestContext.Current.CancellationToken;
        var hashesBefore = await ReadHashesAsync();
        Assert.All(hashesBefore, hash => Assert.False(PasswordHasher.IsPeppered(hash)));

        await using var server = ServerWithPepper(Pepper);

        // An account signs in with its old password, changes it, and an administrator creates and resets another one.
        using var admin = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(admin, "Admin", "admin")).StatusCode);
        using var user = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(user, "User", "user")).StatusCode);
        var change = await user.PutAsJsonAsync("/api/v1/User/me/password", new ChangePasswordDto { CurrentPassword = "user", Password = "Changed-Pass-8842z!" }, ct);
        Assert.Equal(HttpStatusCode.NoContent, change.StatusCode);
        var created = await admin.PostAsJsonAsync("/api/v1/User", new AddUserDto { Username = "new-user", Password = "Created-Pass-5521y!", UserTypeId = (int)PrimaryKeys.UserTypes.User }, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var other = server.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(other, "User", "Changed-Pass-8842z!")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(other, "new-user", "Created-Pass-5521y!")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(other, "new-user", "wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(other, "nobody", "wrong")).StatusCode);

        var hashesAfter = await ReadHashesAsync();
        Assert.Equal(hashesBefore.Count + 1, hashesAfter.Count);
        Assert.All(hashesAfter, hash => Assert.True(Hasher(Pepper).UsesCurrentPepper(hash)));

        // The old hashes are gone from the files too, not only from the table.
        var files = await ReadDatabaseFilesAsync();
        Assert.All(hashesBefore, hash => Assert.DoesNotContain(hash, files, StringComparison.Ordinal));

        // Starting again with the same pepper changes nothing.
        await using var restarted = ServerWithPepper(Pepper);
        using var afterRestart = restarted.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(afterRestart, "Admin", "admin")).StatusCode);
        Assert.Equal(hashesAfter, await ReadHashesAsync());
    }

    [Theory]
    [InlineData("", "is not set")]
    [InlineData(OtherPepper, "is not the pepper")]
    public async Task AMissingOrDifferentPepper_StopsTheStart_AndLeavesTheHashesAlone(string pepper, string expectedError)
    {
        await using (var server = ServerWithPepper(Pepper))
        {
            _ = server.Server;
        }

        var hashes = await ReadHashesAsync();

        await using var misconfigured = ServerWithPepper(pepper);
        var error = Assert.Throws<InvalidOperationException>(() => misconfigured.Server);

        Assert.Contains(expectedError, error.Message);
        Assert.Equal(hashes, await ReadHashesAsync());
    }

    [Fact]
    public async Task AShortPepper_StopsTheStart_WithoutShowingIt()
    {
        await using var server = ServerWithPepper("too-short-pepper");

        var error = Assert.Throws<OptionsValidationException>(() => server.Server);

        Assert.Contains("at least 32 characters", error.Message);
        Assert.DoesNotContain("too-short-pepper", error.Message);
    }

    private static PasswordHasher Hasher(string? pepper) => new(Options.Create(new PasswordOptions { Pepper = pepper }));

    private WebApplicationFactory<Program> ServerWithPepper(string pepper)
        => _factory.WithWebHostBuilder(builder => builder.UseSetting("PasswordOptions:Pepper", pepper));

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password)
        => client.PostAsJsonAsync(
            "/api/v1/User/login",
            new LoginUserDto { Username = username, Password = password },
            TestContext.Current.CancellationToken);

    private async Task<List<string>> ReadHashesAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Users
            .AsNoTracking()
            .OrderBy(u => u.Id)
            .Select(u => u.Password)
            .ToListAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>The raw content of the database file and its write-ahead log.</summary>
    private async Task<string> ReadDatabaseFilesAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var connectionString = scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.GetConnectionString();
        var path = new SqliteConnectionStringBuilder(connectionString).DataSource;

        var content = string.Empty;
        foreach (var file in new[] { path, $"{path}-wal" }.Where(File.Exists))
        {
            await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            content += await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
        }

        return content;
    }
}
